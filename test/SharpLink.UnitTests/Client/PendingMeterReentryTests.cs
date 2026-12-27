using System.Buffers.Binary;
using System.Diagnostics.Metrics;
using System.IO.Pipelines;
using System.Reflection;
using System.Threading.Channels;
using SharpLink.Client;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.UnitTests.Client;

// The meters and the PendingCall pool are process-wide. Observe the actual
// producer, pump and nested rental without unrelated leases or measurements.
[NotInParallel]
public sealed class PendingMeterReentryTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task PendingIncrementAllowsSynchronousCancellation(bool reenter)
    {
        using var cancellation = new CancellationTokenSource();
        using var table = PendingRequestTableTestFixture.Create(1);
        var observer = new Observer();
        var deltas = new List<long>();
        using var listener = Listen("sharplink.requests.pending", delta =>
        {
            deltas.Add(delta);
            if (reenter && delta == 1)
                cancellation.Cancel();
        });

        RpcRequestOperation<int>? operation = null;
        Exception? failure = null;
        var worker = new Thread(() =>
        {
            try
            {
                operation = table.Rent(Int32Codec.Instance, PendingCallKind.Unary, default,
                    cancellation.Token, out _, observer);
                if (!reenter)
                    cancellation.Cancel();
            }
            catch (Exception error) { failure = error; }
        })
        { IsBackground = true };
        worker.Start();
        if (!worker.Join(Timeout))
        {
            // The old callback already cleared the slot and is sleeping in
            // WaitUntilRegistered on the very thread that must mark it.
            worker.Interrupt();
            Ensure(worker.Join(Timeout), "the registration worker did not exit after interruption");
            throw new TimeoutException($"PENDING_METER_SELF_WAIT: cancelled={cancellation.IsCancellationRequested}, " +
                $"slots={table.Count}, active={table.ActiveCount}, deltas=[{string.Join(",", deltas)}]");
        }
        if (failure is not null)
            throw new InvalidOperationException("registration failed", failure);
        await ExpectCancellation(operation!, cancellation.Token);
        Ensure(deltas is [1, -1] && table.Count == 0 && table.ActiveCount == 0 &&
            observer is { Count: 1, Last.RequestPublished: false, Last.Reason: PendingCallCompletionReason.UserCancellation },
            "registration must transfer ownership and complete the unpublished request exactly once");
    }

    [Test]
    [Arguments(true, true)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    public async Task QueueIncrementCannotPublishIntoNextLease(bool reenter, bool bound)
    {
        await using var client = ClientBuilderTestHelper.Build(new TestClientTransportFactory());
        var context = (SharpLinkRuntimeContext)client.RuntimeContext;
        var input = new Pipe();
        var output = new Pipe();
        await using var session = RpcSessionTestFixture.CreateSessionOverTestTransport("meter-publication",
            input.Reader, output.Writer, RpcSessionTestFixture.ClientOptions(context), completeHandshake: false);
        RpcSessionTestFixture.CompleteHandshake(session, ProtocolV2Capabilities.CancellationReason);
        using var lifetime = new CancellationTokenSource();
        await using var connection = new ClientConnection(client, session, lifetime, 1, context);
        var table = connection.PendingCalls;
        using var cancellation = new CancellationTokenSource();
        var first = new Observer();
        var next = new Observer();
        var operation = table.Rent(Int32Codec.Instance, PendingCallKind.Unary, default,
            cancellation.Token, out var id, first);
        var original = PendingRequestTableTestFixture.CaptureSinglePendingCall(table);
        RpcRequestOperation<int>? replacement = null;
        long nextId = 0;
        Exception? callbackFailure = null;
        void CancelAndReuse()
        {
            cancellation.Cancel();
            replacement = table.Rent(Int32Codec.Instance, PendingCallKind.Unary, default, default, out nextId, next);
        }

        var frame = PrepareRequest(session, id);
        var length = frame.WrittenCount;
        long positives = 0;
        long balance = 0;
        var reservations = 0;
        using var listener = Listen("sharplink.send.queue.bytes", bytes =>
        {
            Interlocked.Add(ref balance, bytes);
            if (bytes <= 0)
                return;
            Interlocked.Add(ref positives, bytes);
            if (Interlocked.Increment(ref reservations) == 1 && reenter)
            {
                try { CancelAndReuse(); }
                catch (Exception error) { callbackFailure = error; }
            }
        });
        var binding = bound ? new PreparedContractRoute(session,
            new ContractBindAck(ContractBindStatus.Bound, 1, default, default, 1, default)) : null;
        Ensure(table.TryPublishRequest(id, session, frame, false, default, table, out _, out var rejection, binding),
            $"unexpected publication rejection: {rejection}");
        if (!reenter)
            CancelAndReuse();
        if (callbackFailure is not null)
            throw new InvalidOperationException("synchronous cancellation or rental failed", callbackFailure);
        Ensure(replacement is not null && nextId != id && table.Contains(nextId) &&
            ReferenceEquals(original, PendingRequestTableTestFixture.CaptureSinglePendingCall(table)),
            "the callback must recycle the exact PendingCall into a distinct live generation");

        // A stale MarkRequestPublished would send a spurious Cancel for nextId.
        Ensure(table.TryComplete(nextId, PendingCallCompletionReason.UserCancellation), "lost replacement");
        await ExpectCancellation(operation, cancellation.Token);
        await ExpectCancellation(replacement!, default);
        await session.FlushSendQueueAsync().AsTask().WaitAsync(Timeout);
        var read = await output.Reader.ReadAsync().AsTask().WaitAsync(Timeout);
        var remaining = read.Buffer;
        var frames = new List<(ProtocolV2FrameType Type, ulong Id)>();
        while (ProtocolV2FrameParser.TryReadFrame(ref remaining, context.Protocol, out var header, out var payload))
        {
            frames.Add((header.Type, header.RequestId));
            if (header.Type == ProtocolV2FrameType.Cancel)
                Ensure(ProtocolV2PayloadCodec.ReadCancelReason(payload) == ProtocolV2CancelReason.UserCancellation,
                    "unexpected cancellation reason");
        }
        var wireLength = read.Buffer.Length;
        Ensure(remaining.IsEmpty, "partial frame after flush");
        output.Reader.AdvanceTo(read.Buffer.End);
        Ensure(first is { Count: 1, Last.RequestPublished: true } &&
            next is { Count: 1, Last.RequestPublished: false } &&
            frames.Count == 2 && frames[0] == (ProtocolV2FrameType.Request, (ulong)id) &&
            frames[1] == (ProtocolV2FrameType.Cancel, (ulong)id),
            $"QUEUE_METER_STALE_PUBLICATION: original={first.Last.RequestPublished}, " +
            $"replacement={next.Last.RequestPublished}, frames=[{string.Join(",", frames)}]");
        Ensure(reservations == 2 && positives == wireLength && positives > length && balance == 0 &&
            session.QueuedSendBytes == 0 && table.Count == 0 && connection.ActiveCallCount == 0,
            "the Request and its Cancel must each account for exactly their wire bytes");
        await input.Writer.CompleteAsync();
        await output.Reader.CompleteAsync();
    }

    [Test]
    public async Task BatchTimerDisposalCannotPublishIntoNextLease()
    {
        var clock = new SendPumpDeadlineDisposalTests.BatchClock { ThrowOnDispose = false };
        await using var client = ClientBuilderTestHelper.Build(new TestClientTransportFactory(),
            builder => builder.UseTimeProvider(clock));
        var context = (SharpLinkRuntimeContext)client.RuntimeContext;
        var input = new Pipe();
        var output = new Pipe();
        var flush = new RpcSessionFlushOptions(1024, SendPumpDeadlineDisposalTests.BatchDelay);
        await using var session = RpcSessionTestFixture.CreateSessionOverTestTransport("timer-publication",
            input.Reader, output.Writer, RpcSessionTestFixture.ClientOptions(context, flush), completeHandshake: false);
        RpcSessionTestFixture.CompleteHandshake(session, ProtocolV2Capabilities.CancellationReason);
        using var lifetime = new CancellationTokenSource();
        await using var connection = new ClientConnection(client, session, lifetime, 1, context);
        var table = connection.PendingCalls;
        using var cancellation = new CancellationTokenSource();
        var first = new Observer();
        var next = new Observer();
        long balance = 0;
        long positives = 0;
        using var listener = Listen("sharplink.send.queue.bytes", delta =>
        {
            Interlocked.Add(ref balance, delta);
            if (delta > 0)
                Interlocked.Add(ref positives, delta);
        });

        // The manual clock never advances. Only the next enqueue can claim this batch timer.
        Ensure(session.TryEnqueuePreparedFrame(PrepareRequest(session, long.MaxValue), false, default, null,
            out _, out var error), $"failed to stage a frame: {error}");
        await clock.Armed.Task.WaitAsync(Timeout);

        // Rent and recycle on one thread so the same pool shard supplies both calls.
        var operation = table.Rent(Int32Codec.Instance, PendingCallKind.Unary, default,
            cancellation.Token, out var id, first);
        var original = PendingRequestTableTestFixture.CaptureSinglePendingCall(table);
        var gate = (Lock)original.GetType().GetProperty("CompletionGate")!.GetValue(original)!;
        RpcRequestOperation<int>? replacement = null;
        long nextId = 0;
        var held = true;
        clock.OnDispose = () =>
        {
            clock.OnDispose = null;
            held = gate.IsHeldByCurrentThread;
            cancellation.Cancel();
            replacement = table.Rent(Int32Codec.Instance, PendingCallKind.Unary, default, default, out nextId, next);
        };
        var binding = new PreparedContractRoute(session,
            new ContractBindAck(ContractBindStatus.Bound, 1, default, default, 1, default));
        Ensure(table.TryPublishRequest(id, session, PrepareRequest(session, id), true, default, null,
            out var emission, out var rejection, binding), $"unexpected publication rejection: {rejection}");
        Ensure(!held && replacement is not null && nextId != id &&
            ReferenceEquals(original, PendingRequestTableTestFixture.CaptureSinglePendingCall(table)),
            "timer disposal must cancel and reuse the same pending call outside its gate before publication returns");
        Ensure(table.TryComplete(nextId, PendingCallCompletionReason.UserCancellation), "lost replacement");
        await ExpectCancellation(operation, cancellation.Token);
        await ExpectCancellation(replacement!, default);
        await session.FlushSendQueueAsync().AsTask().WaitAsync(Timeout);
        await emission.AsTask().WaitAsync(Timeout);
        var read = await output.Reader.ReadAsync().AsTask().WaitAsync(Timeout);
        var remaining = read.Buffer;
        Ensure(ProtocolV2FrameParser.TryReadFrame(ref remaining, context.Protocol, out var staged, out _) &&
            staged.Type == ProtocolV2FrameType.Request && staged.RequestId == (ulong)long.MaxValue &&
            ProtocolV2FrameParser.TryReadFrame(ref remaining, context.Protocol, out var request, out _) &&
            request.Type == ProtocolV2FrameType.Request && request.RequestId == (ulong)id &&
            ProtocolV2FrameParser.TryReadFrame(ref remaining, context.Protocol, out var cancel, out var payload) &&
            cancel.Type == ProtocolV2FrameType.Cancel && cancel.RequestId == (ulong)id &&
            ProtocolV2PayloadCodec.ReadCancelReason(payload) == ProtocolV2CancelReason.UserCancellation &&
            remaining.IsEmpty, "only the published request may receive a Cancel, after its Request");
        Ensure(first is { Count: 1, Last.RequestPublished: true } && next is { Count: 1, Last.RequestPublished: false } &&
            positives == read.Buffer.Length && balance == 0 && session.QueuedSendBytes == 0 &&
            table.Count == 0 && connection.ActiveCallCount == 0, "both pending leases and all bytes must drain");
        output.Reader.AdvanceTo(read.Buffer.End);
        await input.Writer.CompleteAsync();
        await output.Reader.CompleteAsync();
    }

    [Test]
    public async Task RejectedReservedRequestBalancesQueueBytes()
    {
        var input = new Pipe();
        var output = new Pipe();
        await using var session = RpcSessionTestFixture.CreateSessionOverTestTransport("meter-rejection",
            input.Reader, output.Writer, RpcSessionTestFixture.ClientOptions());
        using var table = PendingRequestTableTestFixture.Create(1);
        var observer = new Observer();
        var operation = table.Rent(Int32Codec.Instance, PendingCallKind.Unary, default, default,
            out var id, observer);
        var frame = PrepareRequest(session, id);
        // Force the same failed TryWrite as a stop racing the reservation, without
        // depending on where the production metric is emitted relative to TryWrite.
        await session.FlushSendQueueAsync().AsTask().WaitAsync(Timeout);
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var pump = typeof(RpcSession).GetField("_pump", flags)!.GetValue(session)!;
        var queue = (Channel<OwnedFrame>)pump.GetType().GetField("_normalQueue", flags)!.GetValue(pump)!;
        Ensure(queue.Writer.TryComplete(), "normal queue already closed");
        long balance = 0;
        using var listener = Listen("sharplink.send.queue.bytes", delta => Interlocked.Add(ref balance, delta));
        // An observer is for failures after admission. It must not consume a
        // still-locked request for an append that the caller sees as refused.
        Ensure(!table.TryPublishRequest(id, session, frame, false, default, table, out var emission, out var rejection)
            && rejection is SharpLinkException { Code: SharpLinkErrorCode.ConnectionClosed }
            && emission.IsCompletedSuccessfully && balance == 0 && session.QueuedSendBytes == 0
            && table.Count == 1 && observer.Count == 0,
            "a refused append must refund its reservation and leave no net metric delta");
        Ensure(table.TryComplete(id, PendingCallCompletionReason.UserCancellation) &&
            observer is { Count: 1, Last.RequestPublished: false }, "a failed append cannot mark the request published");
        await ExpectCancellation(operation, default);
        await input.Writer.CompleteAsync();
        await output.Reader.CompleteAsync();
    }

    private static IRpcByteBufferWriter PrepareRequest(RpcSession session, long id)
    {
        var writer = session.RentFrameWriter();
        using (writer.BeginPacketScope(ProtocolV2FrameType.Request, ProtocolV2FrameFlags.None, (ulong)id))
        {
            var prefix = writer.GetSpan(ProtocolV2Constants.RequestPrefixBytes);
            BinaryPrimitives.WriteInt64LittleEndian(prefix, 1);
            BinaryPrimitives.WriteInt64LittleEndian(prefix[8..], 1);
            writer.Advance(ProtocolV2Constants.RequestPrefixBytes);
        }
        return session.PrepareOutboundFrame(writer, default);
    }

    private static MeterListener Listen(string name, Action<long> record)
    {
        var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, owner) =>
        {
            if (instrument.Meter.Name == "SharpLink" && instrument.Name == name)
                owner.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, delta, _, _) => record(delta));
        listener.Start();
        return listener;
    }

    private static async Task ExpectCancellation(RpcRequestOperation<int> operation, CancellationToken expected)
    {
        try { await operation.AsValueTask().AsTask().WaitAsync(Timeout); }
        catch (OperationCanceledException error) when (error.CancellationToken == expected) { return; }
        throw new InvalidOperationException("expected user cancellation");
    }

    private static void Ensure(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private sealed class Observer : IPendingCallCompletionObserver
    {
        internal int Count;
        internal PendingCallCompletion Last;
        public void OnResponseObserved() { }
        public void OnPendingCallCompleted(in PendingCallCompletion completion)
        {
            Count++;
            Last = completion;
        }
    }
}
