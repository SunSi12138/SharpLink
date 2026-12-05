using System.Buffers;
using System.Collections.Generic;
using System.IO.Pipelines;
using System.Reflection;
using SharpLink.Client;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.UnitTests.Client;

public class ClientStreamProducerDeadlineTests
{
    [Test]
    public async Task ExpiredCallShouldNotReenterProducerBeforeDeadlineTimerRuns()
    {
        var timeProvider = new ManualTimeProvider();
        var transport = new TestClientTransportFactory();
        await using var client = ClientBuilderTestHelper.Build(
            transport,
            builder => builder.UseTimeProvider(timeProvider));
        await client.ConnectAsync();

        var connection = GetOnlyReadyConnection(client);
        var deadline = RpcDeadline.Create(TimeSpan.FromSeconds(1), timeProvider);
        var codec = client.RuntimeContext.Codecs.GetCodec<int>();
        var operation = connection.PendingCalls.Rent(
            codec,
            PendingCallKind.ClientStreaming,
            deadline,
            CancellationToken.None,
            out var requestId,
            hasResponsePayload: true,
            responseNullable: false);
        var producerToken = connection.PendingCalls.GetProducerCancellationToken(requestId);
        var producer = new MoveNextProbeStream();

        // Cross the monotonic boundary without running the pending-call deadline timer. The
        // producer-side re-entry claimant, not timer scheduling, must stop the next MoveNextAsync.
        timeProvider.AdvanceWithoutRunningTimers(TimeSpan.FromSeconds(1));
        var sendFailure = await CaptureSharpLinkExceptionAsync(
            connection.SendClientStreamAsync(
                requestId,
                0,
                producer,
                codec,
                producerToken));

        Ensure(sendFailure.Code == SharpLinkErrorCode.DeadlineExceeded,
            "producer re-entry after the frozen deadline must fail as DeadlineExceeded");
        Ensure(producer.MoveNextCalls == 0,
            "an expired call must not invoke user MoveNextAsync before observing its terminal owner");

        var operationFailure = await CaptureSharpLinkExceptionAsync(
            operation.AsValueTask().AsTask());
        Ensure(operationFailure.Code == SharpLinkErrorCode.DeadlineExceeded,
            "the owning pending operation must publish the same deadline terminal");
    }

    [Test]
    public async Task StreamCodecCapabilityShouldBeReadOncePerClientStream()
    {
        var transport = new TestClientTransportFactory();
        await using var client = ClientBuilderTestHelper.Build(transport);
        await client.ConnectAsync();

        var connection = GetOnlyReadyConnection(client);
        var responseCodec = client.RuntimeContext.Codecs.GetCodec<int>();
        _ = connection.PendingCalls.Rent(
            responseCodec,
            PendingCallKind.ClientStreaming,
            default,
            CancellationToken.None,
            out var requestId,
            hasResponsePayload: true,
            responseNullable: false);
        var producerToken = connection.PendingCalls.GetProducerCancellationToken(requestId);
        var codec = new CountingNonExactSizedIntCodec();

        await connection.SendClientStreamAsync(
            requestId,
            0,
            Values(1, 2, 3),
            codec,
            producerToken);

        Ensure(codec.CanExactSizeReadCount == 1,
            "the client stream must read CanExactSize once for the whole stream");
        Ensure(codec.TryGetEncodedSizeCount == 0,
            "a codec that cannot exact-size must never enter per-item sizing");
        Ensure(codec.SerializeCount == 3,
            "the unsized client stream must still serialize every item exactly once");
    }

    [Test]
    public async Task ExactSizeClientStreamShouldHoistCapabilityAndWaitForCreditBeforeSerializeSized()
    {
        const int itemCount = 3;
        const int flowWindowBytes = itemCount * sizeof(int);

        await using var owner = ClientBuilderTestHelper.Build(new TestClientTransportFactory());
        var runtimeContext = (SharpLinkRuntimeContext)owner.RuntimeContext;
        var input = new Pipe();
        var output = new Pipe();
        await using var session = RpcSessionTestFixture.CreateSessionOverTestTransport(
            "client-stream-sized-capability-hoist",
            input.Reader,
            output.Writer,
            RpcSessionTestFixture.ClientOptions(runtimeContext),
            completeHandshake: false);
        RpcSessionTestFixture.CompleteHandshake(
            session,
            ProtocolV2Capabilities.FlowControl,
            streamReceiveWindowBytes: flowWindowBytes,
            connectionReceiveWindowBytes: flowWindowBytes);
        using var connectionCancellation = new CancellationTokenSource();
        await using var connection = new ClientConnection(
            owner,
            session,
            connectionCancellation,
            maxPendingCalls: 8,
            runtimeContext);

        var responseCodec = runtimeContext.Codecs.GetCodec<int>();
        _ = connection.PendingCalls.Rent(
            responseCodec,
            PendingCallKind.ClientStreaming,
            default,
            CancellationToken.None,
            out var requestId,
            hasResponsePayload: true,
            responseNullable: false);
        var producerToken = connection.PendingCalls.GetProducerCancellationToken(requestId);

        await session.AcquireStreamSendCreditAsync(
            requestId: 72,
            streamId: 0,
            encodedBytes: flowWindowBytes,
            cancellationToken: CancellationToken.None);

        var firstSizeAttempt = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var codec = new CountingExactSizedIntCodec(firstSizeAttempt);
        var send = connection.SendClientStreamAsync(
            requestId,
            0,
            Values(1, 2, 3),
            codec,
            producerToken);

        await firstSizeAttempt.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Ensure(codec.CanExactSizeReadCount == 1,
            "the exact-size client stream must read CanExactSize once before the item loop");
        Ensure(codec.TryGetEncodedSizeCount == 1,
            "the blocked first item must still compute its exact encoded size before waiting for credit");
        Ensure(codec.SerializeSizedCount == 0,
            "SerializeSized must not run while flow credit is exhausted");
        Ensure(!send.IsCompleted,
            "the exact-size client stream must remain blocked until flow credit is restored");
        Ensure(session.PreCreditSerializedByteLimit == 0,
            "the exact-size path must not instantiate the unsized pre-credit budget");

        session.ApplyWindowUpdate(72, new ProtocolV2WindowUpdate(0, flowWindowBytes));
        await send.WaitAsync(TimeSpan.FromSeconds(10));

        Ensure(codec.CanExactSizeReadCount == 1,
            "CanExactSize must stay hoisted across every item in the client stream");
        Ensure(codec.TryGetEncodedSizeCount == itemCount,
            "TryGetEncodedSize must still run once for every client stream item");
        Ensure(codec.SerializeSizedCount == itemCount,
            "SerializeSized must run once per item after credit admission");
    }

    [Test]
    public async Task ClientStreamTerminalShouldWaitForEnumeratorDisposal()
    {
        await VerifyDisposalBeforeTerminalAsync(fault: false, expire: false);
        await VerifyDisposalBeforeTerminalAsync(fault: true, expire: false);
        await VerifyDisposalBeforeTerminalAsync(fault: false, expire: true);
    }

    private static async Task VerifyDisposalBeforeTerminalAsync(bool fault, bool expire)
    {
        var clock = new ManualTimeProvider();
        await using var owner = ClientBuilderTestHelper.Build(
            new TestClientTransportFactory(), builder => builder.UseTimeProvider(clock));
        var runtimeContext = (SharpLinkRuntimeContext)owner.RuntimeContext;
        var input = new Pipe();
        var output = new Pipe();
        await using var session = RpcSessionTestFixture.CreateSessionOverTestTransport(
            "client-stream-disposal-terminal",
            input.Reader, output.Writer, RpcSessionTestFixture.ClientOptions(runtimeContext));
        using var connectionCancellation = new CancellationTokenSource();
        await using var connection = new ClientConnection(
            owner, session, connectionCancellation, maxPendingCalls: 8, runtimeContext);

        var codec = runtimeContext.Codecs.GetCodec<int>();
        var deadline = expire ? RpcDeadline.Create(TimeSpan.FromSeconds(1), clock) : default;
        var operation = connection.PendingCalls.Rent(
            codec, PendingCallKind.ClientStreaming, deadline, CancellationToken.None,
            out var requestId, hasResponsePayload: true, responseNullable: false);
        var outcome = operation.AsValueTask().AsTask();
        var producer = new GatedDisposalStream();
        var send = connection.SendClientStreamAsync(
            requestId, 0, producer, codec, connection.PendingCalls.GetProducerCancellationToken(requestId));
        try
        {
            await producer.DisposalEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Ensure(!send.IsCompleted && producer.DisposeCalls == 1,
                "the producer must be physically suspended in exactly one DisposeAsync");

            // A real send-queue flush after DisposeAsync has entered establishes
            // the publication boundary without a sleep or a server-side race.
            var before = await FlushAndReadDisposalFramesAsync(session, output);
            Ensure(before.Count == 0,
                "no clean or error stream terminal may be published while disposal is pending");

            if (expire)
                clock.AdvanceWithoutRunningTimers(TimeSpan.FromSeconds(1));

            var expected = new InvalidOperationException("injected delayed producer disposal failure");
            if (fault)
                producer.Release.TrySetException(expected);
            else
                producer.Release.TrySetResult();

            Exception? failure = null;
            try { await send.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (Exception exception) { failure = exception; }

            var after = await FlushAndReadDisposalFramesAsync(session, output);
            Ensure(producer.DisposeCalls == 1, "producer disposal must not be repeated");
            if (expire)
            {
                Ensure(failure is SharpLinkException { Code: SharpLinkErrorCode.DeadlineExceeded },
                    "successful disposal crossing the frozen deadline must not publish success");
                Ensure(after.Count == 0, "deadline-owned producer must publish neither clean nor error EOF");
                var terminal = await CaptureSharpLinkExceptionAsync(outcome.WaitAsync(TimeSpan.FromSeconds(5)));
                Ensure(terminal.Code == SharpLinkErrorCode.DeadlineExceeded,
                    "the original pending call must own the deadline terminal");
            }
            else
            {
                Ensure(fault ? ReferenceEquals(failure, expected) : failure is null,
                    "the producer must preserve the disposal outcome");
                Ensure(after.Count == 1 && after[0].Type == ProtocolV2FrameType.StreamComplete &&
                    after[0].RequestId == unchecked((ulong)requestId) &&
                    (after[0].Flags & ProtocolV2FrameFlags.Error) ==
                        (fault ? ProtocolV2FrameFlags.Error : ProtocolV2FrameFlags.None),
                    "exactly one terminal with the disposal outcome must be published");
            }
        }
        finally
        {
            producer.Release.TrySetResult();
            // Drain even if the pre-release wire assertion fails on the old
            // product, so the negative control cannot strand a user callback.
            try { await send.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch { }
            connection.PendingCalls.TryComplete(requestId, PendingCallCompletionReason.ConsumerAbandoned);
            try { await outcome.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch { }
            await output.Reader.CompleteAsync();
            await input.Writer.CompleteAsync();
        }
    }

    private static async Task<List<ProtocolV2FrameHeader>> FlushAndReadDisposalFramesAsync(
        RpcSession session, Pipe output)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        const long marker = 999;
        // Drain already-enqueued frames before inserting the marker, even if
        // a future send-queue policy gives responses a different priority.
        await session.FlushSendQueueAsync(timeout.Token);
        await session.SendRpcErrorWithBackpressureAsync(
            marker, new SharpLinkException(SharpLinkErrorCode.Internal, "wire boundary"), timeout.Token);
        await session.FlushSendQueueAsync(timeout.Token);
        var frames = new List<ProtocolV2FrameHeader>();
        while (true)
        {
            var read = await output.Reader.ReadAsync(timeout.Token);
            var remaining = read.Buffer;
            try
            {
                while (ProtocolV2FrameParser.TryReadFrame(
                    ref remaining, session.RuntimeContext.Protocol, out var header, out _))
                {
                    if (header.Type == ProtocolV2FrameType.Response && header.RequestId == marker)
                    {
                        Ensure(remaining.IsEmpty, "the flushed boundary marker must be the last frame");
                        return frames;
                    }
                    frames.Add(header);
                }
                Ensure(!read.IsCompleted, "the flushed wire boundary marker must be present");
            }
            finally
            {
                output.Reader.AdvanceTo(remaining.Start, remaining.End);
            }
        }
    }

    private sealed class GatedDisposalStream : IAsyncEnumerable<int>, IAsyncEnumerator<int>
    {
        internal readonly TaskCompletionSource DisposalEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int DisposeCalls;

        public int Current => 0;
        public IAsyncEnumerator<int> GetAsyncEnumerator(CancellationToken cancellationToken = default) => this;
        public ValueTask<bool> MoveNextAsync() => ValueTask.FromResult(false);

        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref DisposeCalls);
            DisposalEntered.TrySetResult();
            return new ValueTask(Release.Task);
        }
    }

    private static ClientConnection GetOnlyReadyConnection(SharpLinkClient client)
    {
        var connections = (ClientConnection[])(typeof(SharpLinkClient).GetField(
                "_readyConnections",
                BindingFlags.Instance | BindingFlags.NonPublic)
            ?.GetValue(client) ?? throw new Exception("cannot find ready connection selection snapshot"));
        Ensure(connections.Length == 1, "expected exactly one ready connection");
        return connections[0];
    }

    private static async Task<SharpLinkException> CaptureSharpLinkExceptionAsync(Task operation)
    {
        try
        {
            await operation;
        }
        catch (SharpLinkException exception)
        {
            return exception;
        }
        throw new Exception("expected SharpLinkException");
    }

    private static async Task<SharpLinkException> CaptureSharpLinkExceptionAsync<T>(Task<T> operation)
    {
        try
        {
            _ = await operation;
        }
        catch (SharpLinkException exception)
        {
            return exception;
        }
        throw new Exception("expected SharpLinkException");
    }

    private static void Ensure(bool condition, string message)
    {
        if (!condition)
            throw new Exception(message);
    }

    private static async IAsyncEnumerable<int> Values(params int[] values)
    {
        foreach (var value in values)
        {
            yield return value;
            await Task.Yield();
        }
    }

    private sealed class CountingNonExactSizedIntCodec : IRpcCodec<int>, IRpcSizedCodec<int>
    {
        private int _canExactSizeReadCount;
        private int _tryGetEncodedSizeCount;
        private int _serializeCount;

        internal int CanExactSizeReadCount => Volatile.Read(ref _canExactSizeReadCount);
        internal int TryGetEncodedSizeCount => Volatile.Read(ref _tryGetEncodedSizeCount);
        internal int SerializeCount => Volatile.Read(ref _serializeCount);

        public bool CanExactSize
        {
            get
            {
                Interlocked.Increment(ref _canExactSizeReadCount);
                return false;
            }
        }

        public void Serialize(in int value, IBufferWriter<byte> buffer)
        {
            Interlocked.Increment(ref _serializeCount);
            var span = buffer.GetSpan(sizeof(int));
            BitConverter.TryWriteBytes(span, value);
            buffer.Advance(sizeof(int));
        }

        public int Deserialize(in ReadOnlySequence<byte> buffer)
            => BitConverter.ToInt32(buffer.FirstSpan);

        public bool TryGetEncodedSize(in int value, out int size)
        {
            Interlocked.Increment(ref _tryGetEncodedSizeCount);
            size = sizeof(int);
            return true;
        }

        public bool TryGetEncodedSize(
            in int value,
            out int size,
            out IRpcSizedCodecSnapshot? snapshot)
        {
            Interlocked.Increment(ref _tryGetEncodedSizeCount);
            size = sizeof(int);
            snapshot = null;
            return true;
        }

        public void SerializeSized(
            in int value,
            IBufferWriter<byte> buffer,
            int size,
            IRpcSizedCodecSnapshot? snapshot)
            => throw new InvalidOperationException("non-exact codec must not use SerializeSized");

        public void ReleaseSnapshot(IRpcSizedCodecSnapshot? snapshot)
            => throw new InvalidOperationException("non-exact codec must not release a snapshot");
    }

    private sealed class CountingExactSizedIntCodec(TaskCompletionSource firstSizeAttempt)
        : IRpcCodec<int>, IRpcSizedCodec<int>
    {
        private int _canExactSizeReadCount;
        private int _tryGetEncodedSizeCount;
        private int _serializeSizedCount;

        internal int CanExactSizeReadCount => Volatile.Read(ref _canExactSizeReadCount);
        internal int TryGetEncodedSizeCount => Volatile.Read(ref _tryGetEncodedSizeCount);
        internal int SerializeSizedCount => Volatile.Read(ref _serializeSizedCount);

        public bool CanExactSize
        {
            get
            {
                Interlocked.Increment(ref _canExactSizeReadCount);
                return true;
            }
        }

        public void Serialize(in int value, IBufferWriter<byte> buffer)
            => throw new InvalidOperationException("exact-size client stream must not use Serialize");

        public int Deserialize(in ReadOnlySequence<byte> buffer)
            => BitConverter.ToInt32(buffer.FirstSpan);

        public bool TryGetEncodedSize(in int value, out int size)
        {
            RecordSizeAttempt();
            size = sizeof(int);
            return true;
        }

        public bool TryGetEncodedSize(
            in int value,
            out int size,
            out IRpcSizedCodecSnapshot? snapshot)
        {
            RecordSizeAttempt();
            size = sizeof(int);
            snapshot = null;
            return true;
        }

        public void SerializeSized(
            in int value,
            IBufferWriter<byte> buffer,
            int size,
            IRpcSizedCodecSnapshot? snapshot)
        {
            Ensure(size == sizeof(int), "exact-size client codec must receive the predicted size");
            Ensure(snapshot is null, "test exact-size client codec must not receive a snapshot");
            Interlocked.Increment(ref _serializeSizedCount);
            var span = buffer.GetSpan(sizeof(int));
            BitConverter.TryWriteBytes(span, value);
            buffer.Advance(sizeof(int));
        }

        public void ReleaseSnapshot(IRpcSizedCodecSnapshot? snapshot)
            => Ensure(snapshot is null, "test exact-size client codec must not release a snapshot");

        private void RecordSizeAttempt()
        {
            if (Interlocked.Increment(ref _tryGetEncodedSizeCount) == 1)
                firstSizeAttempt.TrySetResult();
        }
    }

    private sealed class MoveNextProbeStream : IAsyncEnumerable<int>, IAsyncEnumerator<int>
    {
        internal int MoveNextCalls;

        public int Current => 7;

        public IAsyncEnumerator<int> GetAsyncEnumerator(CancellationToken cancellationToken = default)
            => this;

        public ValueTask<bool> MoveNextAsync()
        {
            MoveNextCalls++;
            return ValueTask.FromResult(false);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
