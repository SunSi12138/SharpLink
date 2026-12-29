using System.IO.Pipelines;
using System.Reflection;
using SharpLink.Client;

namespace SharpLink.UnitTests.Client;

public partial class ClientStreamProducerDeadlineTests
{
    [Test]
    [Arguments(false, false, false, false, false)]
    [Arguments(true, false, false, false, false)]
    [Arguments(false, true, false, false, false)]
    [Arguments(true, true, false, false, false)]
    [Arguments(true, true, true, false, false)]
    [Arguments(true, true, false, true, false)]
    [Arguments(true, true, false, true, true)]
    public async Task DisposalAfterSlotRemovalRespectsPublicationAndWinningReason(
        bool duplex, bool published, bool expired, bool remote, bool wireError)
    {
        await using var owner = ClientBuilderTestHelper.Build(new TestClientTransportFactory());
        var context = (SharpLinkRuntimeContext)owner.RuntimeContext;
        var input = new Pipe();
        var output = new Pipe();
        await using var session = RpcSessionTestFixture.CreateSessionOverTestTransport(
            "disposal-after-slot-removal", input.Reader, output.Writer,
            RpcSessionTestFixture.ClientOptions(context), completeHandshake: false);
        RpcSessionTestFixture.CompleteHandshake(session,
            ProtocolV2Capabilities.FlowControl | ProtocolV2Capabilities.CancellationReason,
            streamReceiveWindowBytes: 32768, connectionReceiveWindowBytes: 32768);
        using var lifetime = new CancellationTokenSource();
        await using var connection = new ClientConnection(owner, session, lifetime, 8, context);
        using var caller = new CancellationTokenSource();
        var table = connection.PendingCalls;
        var dispatcher = PooledAsyncStreamDispatcher<int>.Rent(default, Int32Codec.Instance);
        var generation = dispatcher.CapturePhysicalLeaseGeneration();
        var reader = dispatcher.GetAsyncEnumerator();
        var kind = duplex ? PendingCallKind.DuplexStreaming : PendingCallKind.ServerStreaming;
        var id = table.RegisterStream(kind, dispatcher, default, caller.Token);
        dispatcher.SetConsumerAbandonedCallback(connection.ConsumerAbandonedCallback, id);
        session.StreamManager.Register(id, 0, dispatcher);
        try
        {
            if (published)
            {
                PublishFixtureRequest(session, table, id, default, TimeProvider.System);
                await session.FlushSendQueueAsync();
                await session.StreamManager.DispatchChunkAsync(id, 0, new ReadOnlySequence<byte>(new byte[sizeof(int)]));
            }

            // Slot removal has committed, but the first local abort has not acquired
            // its dispatcher lease. The callback cannot wait for its own caller.
            Task? close = null;
            void DisposeAfterRemoval()
            {
                Ensure(!table.Contains(id), "the terminal must have removed the slot");
                close = reader.DisposeAsync().AsTask();
            }
            if (remote)
            {
                using var callback = table.GetProducerCancellationToken(id).Register(DisposeAfterRemoval);
                var error = new ProtocolV2Error(SharpLinkErrorCode.Unavailable, 0, "peer stopped", false);
                Ensure(wireError ? table.DispatchWireError(id, in error) :
                    table.TryComplete(id, PendingCallCompletionReason.RemoteStreamComplete), "peer must win");
            }
            else if (expired)
            {
                dispatcher.SetBeforeProducerOperationAcquireForTests(DisposeAfterRemoval);
                Ensure(table.TryComplete(id, PendingCallCompletionReason.DeadlineExceeded), "deadline must win");
            }
            else
            {
                dispatcher.SetBeforeProducerOperationAcquireForTests(DisposeAfterRemoval);
                caller.Cancel();
            }

            Ensure(close is { IsCompletedSuccessfully: true }, "the reentrant disposal must finish inline");
            Ensure(connection.ActiveCallCount == 0 && session.StreamManager.ActiveStreamCount == 0,
                "the terminal owner must release the slot and route");
            long returned = 0;
            var reason = remote ? ProtocolV2CancelReason.ConsumerAbandoned :
                expired ? ProtocolV2CancelReason.DeadlineExceeded : ProtocolV2CancelReason.UserCancellation;
            var frames = await FlushAndReadDisposalFramesAsync(session, output,
                published ? reason : null, bytes => returned += bytes);
            if (!published)
            {
                Ensure(frames.Count == 0, "abandonment cannot send Cancel for an unpublished request");
                return;
            }
            Ensure(frames.Count == 3 && frames[0].Type == ProtocolV2FrameType.Request &&
                frames[1].Type == ProtocolV2FrameType.WindowUpdate && frames[2].Type == ProtocolV2FrameType.Cancel &&
                frames.TrueForAll(frame => frame.RequestId == unchecked((ulong)id)) && returned == sizeof(int),
                "one credit return must precede the winning terminal's only Cancel");
        }
        finally
        {
            table.TryComplete(id, PendingCallCompletionReason.ConsumerAbandoned);
            await dispatcher.DisposeCapturedLeaseAsync(generation);
            await output.Reader.CompleteAsync();
            await input.Writer.CompleteAsync();
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DuplexCancellationJoinsBufferedDisposalCreditBeforeOneCancel(bool receiveOverflow)
    {
        var timeout = TimeSpan.FromSeconds(10);
        await using var owner = ClientBuilderTestHelper.Build(new TestClientTransportFactory());
        var context = (SharpLinkRuntimeContext)owner.RuntimeContext;
        var input = new Pipe();
        var output = new Pipe();
        await using var session = RpcSessionTestFixture.CreateSessionOverTestTransport(
            "duplex-disposal-credit", input.Reader, output.Writer,
            RpcSessionTestFixture.ClientOptions(context), completeHandshake: false);
        RpcSessionTestFixture.CompleteHandshake(session,
            ProtocolV2Capabilities.FlowControl | ProtocolV2Capabilities.CancellationReason,
            streamReceiveWindowBytes: 32768, connectionReceiveWindowBytes: 32768);
        using var lifetime = new CancellationTokenSource();
        await using var connection = new ClientConnection(owner, session, lifetime, 8, context);
        using var caller = new CancellationTokenSource();
        var table = connection.PendingCalls;
        var dispatcher = PooledAsyncStreamDispatcher<int>.Rent(default, Int32Codec.Instance);
        var generation = dispatcher.CapturePhysicalLeaseGeneration();
        var reader = dispatcher.GetAsyncEnumerator();
        var id = table.RegisterStream(PendingCallKind.DuplexStreaming, dispatcher, default, caller.Token);
        dispatcher.SetConsumerAbandonedCallback(connection.ConsumerAbandonedCallback, id);
        session.StreamManager.Register(id, 0, dispatcher);
        var producer = table.RetainInputProducer(id) ?? throw new Exception("missing input producer");
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        Task? close = null;
        Task? cancel = null;
        try
        {
            PublishFixtureRequest(session, table, id, default, TimeProvider.System);
            await session.FlushSendQueueAsync().AsTask().WaitAsync(timeout);
            Ensure(table.TryStartInputProducer(id, producer), "producer must own the published request");
            const int limit = 4096;
            var count = receiveOverflow ? limit + 1 : 1;
            var payload = new ReadOnlySequence<byte>(new byte[sizeof(int)]);
            for (var i = 0; i < count; i++)
                await session.StreamManager.DispatchChunkAsync(id, 0, payload);

            // Pause inside the last credit publication while keeping the real session
            // accounting and send pump. An overflow frame already returned its own credit.
            var credit = (Action<long, ushort, int>)dispatcher.GetType()
                .GetField("_bytesConsumed", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(dispatcher)!;
            var calls = 0;
            dispatcher.SetBytesConsumedCallback((request, stream, bytes) =>
            {
                Interlocked.Increment(ref calls);
                entered.Set();
                if (!release.Wait(timeout))
                    throw new TimeoutException("the disposal credit callback did not resume");
                credit(request, stream, bytes);
            }, id, 0);

            using var callback = producer.ProducerToken.Register(() =>
            {
                close = LongRunningTestWorker.RunAsync(() => reader.DisposeAsync().AsTask());
                if (!entered.Wait(timeout))
                    throw new TimeoutException("producer cancellation did not reach the disposal callback");
            });
            cancel = LongRunningTestWorker.Run(caller.Cancel);
            await cancel.WaitAsync(timeout);
            Ensure(entered.IsSet && close is { IsCompleted: false } && !table.Contains(id) &&
                connection.ActiveCallCount == 2, "credit must suspend cleanup without blocking cancellation");
            long returned = 0;
            var before = await FlushAndReadDisposalFramesAsync(session, output, onCredit: bytes => returned += bytes);
            Ensure(before.Count > 0 && before[0].Type == ProtocolV2FrameType.Request &&
                !before.Exists(frame => frame.Type == ProtocolV2FrameType.Cancel),
                "Cancel must not pass the outstanding credit callback");

            release.Set();
            await close!.WaitAsync(timeout);
            await SharpLinkClientLifecycleSharedSupport.WaitUntilAsync(
                () => connection.ActiveCallCount == 1, timeout: timeout);
            var after = await FlushAndReadDisposalFramesAsync(session, output,
                ProtocolV2CancelReason.UserCancellation, bytes => returned += bytes);
            Ensure(after.Count == 2 && after[0].Type == ProtocolV2FrameType.WindowUpdate &&
                after[1].Type == ProtocolV2FrameType.Cancel &&
                after.TrueForAll(frame => frame.RequestId == unchecked((ulong)id)),
                "the last credit must be followed by one caller cancellation");
            Ensure(calls == 1 && returned == count * sizeof(int) && session.StreamManager.ActiveStreamCount == 0,
                "all buffered and rejected bytes must return exactly once");
        }
        finally
        {
            release.Set();
            if (cancel is not null)
                await LongRunningTestWorker.JoinAsync(cancel, timeout);
            if (close is not null)
                await LongRunningTestWorker.JoinAsync(close, timeout);
            table.TryComplete(id, PendingCallCompletionReason.ConsumerAbandoned);
            await dispatcher.DisposeCapturedLeaseAsync(generation);
            table.ReleaseInputProducer(producer);
            await output.Reader.CompleteAsync();
            await input.Writer.CompleteAsync();
        }
        Ensure(connection.ActiveCallCount == 0, "all physical owners must be released");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ReceiveOverflowPreservesTheErrorAndRetiresUnreadCreditBeforeCancel(bool duplex)
    {
        await using var owner = ClientBuilderTestHelper.Build(new TestClientTransportFactory());
        var context = (SharpLinkRuntimeContext)owner.RuntimeContext;
        var input = new Pipe();
        var output = new Pipe();
        await using var session = RpcSessionTestFixture.CreateSessionOverTestTransport(
            "overflow-late-disposal", input.Reader, output.Writer,
            RpcSessionTestFixture.ClientOptions(context), completeHandshake: false);
        RpcSessionTestFixture.CompleteHandshake(session,
            ProtocolV2Capabilities.FlowControl | ProtocolV2Capabilities.CancellationReason,
            streamReceiveWindowBytes: 32768, connectionReceiveWindowBytes: 32768);
        using var lifetime = new CancellationTokenSource();
        await using var connection = new ClientConnection(owner, session, lifetime, 8, context);
        using var caller = new CancellationTokenSource();
        var table = connection.PendingCalls;
        var dispatcher = PooledAsyncStreamDispatcher<int>.Rent(default, Int32Codec.Instance);
        var generation = dispatcher.CapturePhysicalLeaseGeneration();
        var kind = duplex ? PendingCallKind.DuplexStreaming : PendingCallKind.ServerStreaming;
        var id = table.RegisterStream(kind, dispatcher, default, caller.Token);
        dispatcher.SetConsumerAbandonedCallback(connection.ConsumerAbandonedCallback, id);
        session.StreamManager.Register(id, 0, dispatcher);
        try
        {
            PublishFixtureRequest(session, table, id, default, TimeProvider.System);
            const int limit = 4096;
            var payload = new ReadOnlySequence<byte>(new byte[sizeof(int)]);
            for (var i = 0; i <= limit; i++)
                await session.StreamManager.DispatchChunkAsync(id, 0, payload);

            // Overflow by itself still allows consumption. Leave one item for
            // a subsequent strong local stop to discard before it sends Cancel.
            var reader = dispatcher.GetAsyncEnumerator();
            for (var i = 1; i < limit; i++)
                Ensure(await reader.MoveNextAsync(), "the overflow must preserve admitted items");
            caller.Cancel();
            long credit = 0;
            var frames = await FlushAndReadDisposalFramesAsync(session, output,
                ProtocolV2CancelReason.UserCancellation, bytes => credit += bytes);
            Ensure(frames.FindAll(frame => frame.Type == ProtocolV2FrameType.Cancel).Count == 1 &&
                connection.ActiveCallCount == 0 && session.StreamManager.ActiveStreamCount == 0,
                "the pending owner must notify the peer without waiting for a future reader");

            Ensure(credit == (limit + 1) * sizeof(int),
                "the peer can use the full connection window as soon as it receives Cancel");
            var failure = await CaptureDisposalFailureAsync(reader.MoveNextAsync().AsTask());
            Ensure(failure is SharpLinkException { Code: SharpLinkErrorCode.ResourceExhausted },
                "a later cancellation must preserve the original receive error");
            await reader.DisposeAsync();

            var late = await FlushAndReadDisposalFramesAsync(session, output, onCredit: bytes => credit += bytes);
            Ensure(late.Count == 0 && credit == (limit + 1) * sizeof(int),
                "late disposal cannot send another Cancel or return the credit twice");
        }
        finally
        {
            table.TryComplete(id, PendingCallCompletionReason.ConsumerAbandoned);
            await dispatcher.DisposeCapturedLeaseAsync(generation);
            await output.Reader.CompleteAsync();
            await input.Writer.CompleteAsync();
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public Task LostDuplexAbortMustNotRetireTheNextRentalDuringProducerCancellation(bool goAway)
        // Each parallel case must be the only user of its closed generic dispatcher pool.
        => goAway
            ? VerifyLostAbortAsync<GoAwayRentalItem>(goAway)
            : VerifyLostAbortAsync<CancellationRentalItem>(goAway);

    private static async Task VerifyLostAbortAsync<TItem>(bool goAway)
    {
        await using var owner = ClientBuilderTestHelper.Build(new TestClientTransportFactory());
        var context = (SharpLinkRuntimeContext)owner.RuntimeContext;
        var input = new Pipe();
        var output = new Pipe();
        await using var session = RpcSessionTestFixture.CreateSessionOverTestTransport(
            "duplex-late-retirement", input.Reader, output.Writer, RpcSessionTestFixture.ClientOptions(context));
        using var lifetime = new CancellationTokenSource();
        await using var connection = new ClientConnection(owner, session, lifetime, 8, context);
        var table = connection.PendingCalls;
        var codec = new RentalCodec<TItem>();
        var dispatcher = PooledAsyncStreamDispatcher<TItem>.Rent(default, codec);
        var first = dispatcher.CapturePhysicalLeaseGeneration();
        var id = table.RegisterStream(PendingCallKind.DuplexStreaming, dispatcher, default, default);
        dispatcher.SetConsumerAbandonedCallback(connection.ConsumerAbandonedCallback, id);
        session.StreamManager.Register(id, 0, dispatcher);
        var token = table.GetProducerCancellationToken(id);
        var reader = dispatcher.GetAsyncEnumerator();
        // An independently completed route leaves no registration or abort lease.
        dispatcher.Complete(exception: null);
        PooledAsyncStreamDispatcher<TItem>? next = null;
        long second = 0;
        var returned = 0;
        var claimed = StreamLocalAbortResult.None;
        try
        {
            using var callback = token.Register(() =>
            {
                session.StreamManager.Unregister(id, 0);
                var closed = reader.DisposeAsync();
                Ensure(closed.IsCompletedSuccessfully, "the detached old reader must dispose synchronously");
                closed.GetAwaiter().GetResult();
                next = PooledAsyncStreamDispatcher<TItem>.Rent(default, codec);
                second = next.CapturePhysicalLeaseGeneration();
                next.SetAfterReturnTransitionForTests(() => Interlocked.Increment(ref returned));
                var nextAbort = (IStreamLocalAbortDispatcher)next;
                Ensure(nextAbort.TryCompleteLocalAbort(first, new OperationCanceledException()) ==
                    StreamLocalAbortResult.ConsumerOwnsCancellation, "a stale claim must leave the next reader live");
                claimed = nextAbort.TryCompleteLocalAbort(second, new InvalidOperationException("second rental"));
                var disposed = next.DisposeAsync();
                Ensure(disposed.IsCompletedSuccessfully, "the new reader must dispose synchronously");
                disposed.GetAwaiter().GetResult();
            });
            if (goAway)
                table.ApplyGoAway(0, new SharpLinkException(SharpLinkErrorCode.Unavailable, "draining"));
            else
                Ensure(table.TryComplete(id, PendingCallCompletionReason.UserCancellation),
                    "the old pending request must finish");
            Ensure(next is not null && ReferenceEquals(dispatcher, next) && first != second &&
                claimed == StreamLocalAbortResult.Claimed, "the callback must rent and abort the same object");
            Ensure(returned == 0, "the failed old claim must leave the next rental retained");
            var abort = (IStreamLocalAbortDispatcher)dispatcher;
            await abort.RetireLocalAbortBufferAsync(first);
            Ensure(returned == 0, "an old retirement cannot release the new retention");
            await abort.RetireLocalAbortBufferAsync(second);
            Ensure(returned == 1, "only the new generation may retire its abort");
        }
        finally
        {
            table.TryComplete(id, PendingCallCompletionReason.ConsumerAbandoned);
            await dispatcher.DisposeCapturedLeaseAsync(first);
            if (next is not null)
            {
                await ((IStreamLocalAbortDispatcher)next).RetireLocalAbortBufferAsync(second);
                await next.DisposeCapturedLeaseAsync(second);
            }
            await output.Reader.CompleteAsync();
            await input.Writer.CompleteAsync();
        }
    }

    private sealed class GoAwayRentalItem;
    private sealed class CancellationRentalItem;

    private sealed class RentalCodec<TItem> : IRpcCodec<TItem>
    {
        public void Serialize(in TItem value, IBufferWriter<byte> buffer) => throw new NotSupportedException();
        public TItem Deserialize(in ReadOnlySequence<byte> buffer) => throw new NotSupportedException();
    }
}
