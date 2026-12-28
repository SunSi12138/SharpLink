using System.Buffers.Binary;
using System.IO.Pipelines;
using SharpLink.Client;
using static SharpLink.UnitTests.Runtime.BackpressuredSendOwnershipTests;

namespace SharpLink.UnitTests.Runtime;

[NotInParallel]
public sealed class SendFrameConstructionTests
{
    [Test]
    [Arguments("send")]
    [Arguments("flush")]
    [Arguments("backpressure")]
    [Arguments("window")]
    [Arguments("cancel")]
    [Arguments("receipt")]
    [Arguments("cleanup")]
    public async Task UnreadableMemoryMustNotTransferTheFrameToThePump(string path)
    {
        await using var fixture = new Fixture();
        var session = fixture.Session;
        var writer = new FailingWriter();
        var control = path == "window" ? ProtocolV2FrameType.WindowUpdate : ProtocolV2FrameType.Cancel;
        if (path is "window" or "cancel")
        {
            using var packet = writer.BeginPacketScope(control, ProtocolV2FrameFlags.None, 1);
            if (control == ProtocolV2FrameType.WindowUpdate)
                ProtocolV2PayloadCodec.WriteWindowUpdate(writer, new ProtocolV2WindowUpdate(1, 10));
        }
        else
        {
            fixture.WriteFrame(writer, 1, sizeof(int));
        }
        writer.Fail = "memory";
        writer.FailCleanup = path == "cleanup";
        Exception? failure = null;
        try
        {
            switch (path)
            {
                case "send":
                    session.SendPacket(writer);
                    break;
                case "window":
                case "cancel":
                    session.SendStreamControl(writer, control);
                    break;
                case "flush":
                    await session.SendPacketAndFlushAsync(writer);
                    break;
                case "backpressure":
                    await session.SendPacketWithBackpressureAsync(writer);
                    break;
                default:
                    var prepared = session.PrepareOutboundFrame(writer, default);
                    var accepted = session.TryEnqueuePreparedFrame(
                        prepared, true, default, null, out var emission, out failure);
                    Ensure(!accepted && emission == default && failure is not null,
                        "a failed construction must be a synchronous rejection without a receipt");
                    break;
            }
        }
        catch (Exception exception) when (path is not ("receipt" or "cleanup"))
        {
            failure = exception;
        }

        if (writer.FailCleanup)
        {
            Ensure(failure is AggregateException { InnerExceptions: [var read, var cleanup] } &&
                   ReferenceEquals(read, writer.ReadFailure) && ReferenceEquals(cleanup, writer.CleanupFailure),
                "report both frame construction and cleanup failures");
        }
        else
        {
            Ensure(ReferenceEquals(failure, writer.ReadFailure), "preserve the original getter failure");
        }
        await VerifyNextFrame(fixture, writer);
    }

    [Test]
    public async Task AcceptedOneWayKeepsThePooledWriterAndByteChargeUntilFlush()
    {
        await using var fixture = new Fixture();
        var session = fixture.Session;
        var route = new PreparedContractRoute(session, default);
        var pool = session.RuntimeContext.Buffers;
        var writer = SharpLinkClient.RentSmallOneWayWriter(session);
        using (writer.BeginPlainOneWay(1, 2, 3))
        {
            writer.GetSpan(1)[0] = 42;
            writer.Advance(1);
        }
        var length = writer.WrittenCount;
        var prepared = session.PrepareOutboundFrame(writer, default);
        Ensure(session.TryEnqueuePreparedRequest(route, prepared, false, default, null,
                out var emission, out var rejection) && emission == default && rejection is null,
            "a plain OneWay is complete locally once the pump accepts it");
        await fixture.Output.FirstFlushEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Ensure(route.Retire().IsCompletedSuccessfully, "route retirement can finish before the transport flushes");
        Ensure(session.QueuedSendBytes == length && pool.CountRetainedCopiesForTests(writer) == 0,
            "an in-flight OneWay must retain the exact encoded byte charge and its writer");

        // Rent the flush marker before releasing the first write so it cannot reuse this writer.
        var flushed = session.FlushSendQueueAsync();
        fixture.Output.Release();
        await flushed.AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        Ensure(session.QueuedSendBytes == 0 && pool.CountRetainedCopiesForTests(writer) == 1,
            "flush must refund the charge and return the writer exactly once");
        Ensure(await fixture.ReadRequestIdsAsync() is [1], "only the accepted request should be on the wire");
        await VerifyV4RouteTablePriorityAndVectoredSendAsync();
    }

    [Test]
    [Arguments("retired")]
    [Arguments("memory")]
    [Arguments("count")]
    [Arguments("span")]
    [Arguments("full")]
    [Arguments("disconnect")]
    public async Task RejectedOneWayMustReturnTheWriterAndPreserveBothFailures(string path)
    {
        await using var fixture = new Fixture(32 * 1024);
        var session = fixture.Session;
        var route = new PreparedContractRoute(session, default);
        var writer = Request(1, path == "full" ? 32 * 1024 : 0, ProtocolV2FrameFlags.OneWay);
        writer.FailCleanup = true;
        var prepared = session.PrepareOutboundFrame(writer, default);
        var disconnect = new SharpLinkException(SharpLinkErrorCode.ConnectionClosed, "closed during capture");
        Task? drain = null;
        if (path == "retired")
            await route.Retire();
        else if (path is "memory" or "count" or "span")
            writer.Fail = path;
        else if (path == "disconnect")
            writer.OnMemory = () =>
            {
                drain = route.Retire();
                Ensure(!drain.IsCompleted, "retirement must wait for the current publisher");
                session.NotifyDisconnected(disconnect);
            };

        var accepted = session.TryEnqueuePreparedRequest(route, prepared, false, default, null,
            out var emission, out var rejection);
        Ensure(!accepted && emission == default, "a rejected OneWay must not produce a receipt");
        Ensure(rejection is AggregateException { InnerExceptions: [var primary, var cleanup] } &&
               ReferenceEquals(cleanup, writer.CleanupFailure) && (path switch
               {
                   "retired" => primary is SharpLinkException { Code: SharpLinkErrorCode.Unavailable },
                   "memory" or "count" or "span" => ReferenceEquals(primary, writer.ReadFailure),
                   "full" => primary is SharpLinkException
                   {
                       Code: SharpLinkErrorCode.ResourceExhausted,
                       DetailCode: SharpLinkErrorDetails.ResourceExhausted.SendQueueCapacity
                   },
                   _ => ReferenceEquals(primary, disconnect)
               }), "the original rejection must precede the exact return failure");
        Ensure(route.Retire().IsCompletedSuccessfully, "rejection must release the publisher");
        if (path == "disconnect")
        {
            Ensure(drain is { IsCompletedSuccessfully: true } && writer.Returns == 1 && session.QueuedSendBytes == 0,
                "disconnect during capture must leave no publisher, writer or queued bytes");
            return;
        }
        await VerifyNextFrame(fixture, writer);
    }

    [Test]
    [Arguments("count", false)]
    [Arguments("span", false)]
    [Arguments("memory", false)]
    [Arguments("count", true)]
    [Arguments("span", true)]
    [Arguments("memory", true)]
    public async Task FailedPendingFrameMustBeRejectedBeforeItsPublication(string getter, bool failCleanup)
    {
        await using var fixture = new Fixture();
        using var table = PendingRequestTableTestFixture.Create(1);
        var owner = new Observer();
        var operation = table.Rent(Int32Codec.Instance, PendingCallKind.Unary, default, default, out var id, owner);
        var writer = Request(id);
        writer.FailCleanup = failCleanup;
        var prepared = fixture.Session.PrepareOutboundFrame(writer, default);
        writer.Fail = getter;
        var published = table.TryPublishRequest(id, fixture.Session, prepared, false, default, table,
            out var emission, out var rejection);
        Ensure(!published && emission == default, "a failed frame cannot publish a receipt");
        if (failCleanup)
        {
            Ensure(rejection is AggregateException { InnerExceptions: [var read, var cleanup] } &&
                   ReferenceEquals(read, writer.ReadFailure) && ReferenceEquals(cleanup, writer.CleanupFailure),
                "the getter failure and return failure must both reach the caller");
        }
        else
        {
            Ensure(ReferenceEquals(rejection, writer.ReadFailure), "return the original getter failure");
        }
        Ensure(table.DispatchError(id, writer.ReadFailure), "the rejected request must remain caller-owned");
        try
        {
            await operation.AsValueTask();
            throw new InvalidOperationException("the failed request succeeded");
        }
        catch (Exception error) when (ReferenceEquals(error, writer.ReadFailure)) { }
        Ensure(table.Count == 0 && table.ActiveCount == 0 && owner is { Count: 1, Published: false },
            "release exactly one unpublished pending slot");
        await VerifyNextFrame(fixture, writer);
    }

    [Test]
    public async Task ReaderCallbackCannotPublishAfterItTerminatesAndReusesTheSlot()
    {
        await using var fixture = new Fixture();
        using var table = PendingRequestTableTestFixture.Create(1);
        var first = new Observer();
        var second = new Observer();
        var operation = table.Rent(Int32Codec.Instance, PendingCallKind.Unary, default, default, out var id, first);
        var original = PendingRequestTableTestFixture.CaptureSinglePendingCall(table);
        var writer = Request(id);
        var prepared = fixture.Session.PrepareOutboundFrame(writer, default);
        RpcRequestOperation<int>? replacement = null;
        long nextId = 0;
        writer.OnMemory = () =>
        {
            Ensure(table.DispatchError(id, writer.ReadFailure), "the getter must win the terminal race");
            replacement = table.Rent(Int32Codec.Instance, PendingCallKind.Unary, default, default, out nextId, second);
        };
        var published = table.TryPublishRequest(id, fixture.Session, prepared, false, default, table,
            out var emission, out var rejection);
        if (!published && rejection is null)
            fixture.Session.RuntimeContext.Buffers.Return(prepared);
        Ensure(!published && rejection is null && emission == default, "a retired request cannot publish");
        Ensure(replacement is not null && nextId != id &&
               ReferenceEquals(original, PendingRequestTableTestFixture.CaptureSinglePendingCall(table)),
            "the callback must reuse the same pooled pending call");
        Ensure(table.DispatchError(nextId, writer.ReadFailure), "complete the replacement");
        await ObserveFailure(operation, writer.ReadFailure);
        await ObserveFailure(replacement!, writer.ReadFailure);
        Ensure(first is { Count: 1, Published: false } && second is { Count: 1, Published: false },
            "neither request was published");
        await VerifyNextFrame(fixture, writer);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task QueueRejectionAndWriterCleanupBothReachTheCaller(bool pending)
    {
        await using var fixture = new Fixture(32 * 1024);
        using var table = PendingRequestTableTestFixture.Create(1);
        var operation = table.Rent<int>(out var id);
        var writer = Request(id, payloadBytes: 32 * 1024);
        writer.FailCleanup = true;
        var session = fixture.Session;
        var prepared = session.PrepareOutboundFrame(writer, default);
        var accepted = pending
            ? table.TryPublishRequest(id, session, prepared, false, default, table, out var emission, out var rejection)
            : session.TryEnqueuePreparedFrame(prepared, true, default, null, out emission, out rejection);
        Ensure(!accepted && emission == default && rejection is AggregateException
        { InnerExceptions: [SharpLinkException { Code: SharpLinkErrorCode.ResourceExhausted }, var cleanup] }
               && ReferenceEquals(cleanup, writer.CleanupFailure), "cleanup cannot hide a capacity rejection");
        Ensure(table.DispatchError(id, writer.ReadFailure), "finish the pending operation");
        await ObserveFailure(operation, writer.ReadFailure);
        await VerifyNextFrame(fixture, writer);
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task ImpossibleAsyncFramePreservesRejectionAndWriterFailure(bool flush, bool cancel)
    {
        await using var fixture = new Fixture(32 * 1024);
        using var cancellation = new CancellationTokenSource();
        if (cancel)
            cancellation.Cancel();
        var writer = new FailingWriter { FailCleanup = true };
        fixture.WriteFrame(writer, 1, 32 * 1024);
        var send = flush
            ? fixture.Session.SendPacketAndFlushAsync(writer, cancellation.Token)
            : fixture.Session.SendPacketWithBackpressureAsync(writer, cancellation.Token);
        Ensure(send.IsFaulted, "an impossible reservation must fault immediately even with a throwing writer");
        try
        {
            await send;
            throw new InvalidOperationException("The impossible send succeeded.");
        }
        catch (AggregateException failure)
        {
            Ensure(failure.InnerExceptions is [var primary, var cleanup] &&
                   ReferenceEquals(cleanup, writer.CleanupFailure) &&
                   (cancel ? primary is OperationCanceledException error && error.CancellationToken == cancellation.Token
                       : primary is SharpLinkException
                       {
                           Code: SharpLinkErrorCode.ResourceExhausted,
                           DetailCode: SharpLinkErrorDetails.ResourceExhausted.SendQueueCapacity
                       }), "preserve cancellation or the capacity error ahead of the exact cleanup failure");
        }
        Ensure(fixture.Session.CaptureBackpressuredSendDrain().IsCompletedSuccessfully,
            "an impossible frame must never register a capacity waiter");
        await VerifyNextFrame(fixture, writer);
    }

    private static async Task ObserveFailure(RpcRequestOperation<int> operation, Exception failure)
    {
        try { await operation.AsValueTask(); }
        catch (Exception error) when (ReferenceEquals(error, failure)) { return; }
        throw new InvalidOperationException("The failed operation unexpectedly succeeded.");
    }

    private static FailingWriter Request(long id, int payloadBytes = 0,
        ProtocolV2FrameFlags flags = ProtocolV2FrameFlags.HasReturn)
    {
        var writer = new FailingWriter();
        using var packet = writer.BeginPacketScope(ProtocolV2FrameType.Request, flags, (ulong)id);
        var span = writer.GetSpan(ProtocolV2Constants.RequestPrefixBytes + payloadBytes);
        BinaryPrimitives.WriteInt64LittleEndian(span, 1);
        BinaryPrimitives.WriteInt64LittleEndian(span[8..], 1);
        span.Slice(ProtocolV2Constants.RequestPrefixBytes, payloadBytes).Clear();
        writer.Advance(ProtocolV2Constants.RequestPrefixBytes + payloadBytes);
        return writer;
    }

    private sealed class Observer : IPendingCallCompletionObserver
    {
        internal bool Published;
        internal int Count;
        public void OnResponseObserved() { }
        public void OnPendingCallCompleted(in PendingCallCompletion completion)
        {
            Count++;
            Published |= completion.RequestPublished;
        }
    }

    private static async Task VerifyNextFrame(Fixture fixture, FailingWriter writer)
    {
        Ensure(writer.Returns == 1 && fixture.Session.QueuedSendBytes == 0,
            "return the unpublished writer exactly once without reserving send credit");
        fixture.Output.Release();
        await fixture.Session.SendPacketAndFlushAsync(fixture.Frame(2, sizeof(int))).AsTask()
            .WaitAsync(TimeSpan.FromSeconds(10));
        var ids = await fixture.ReadRequestIdsAsync();
        Ensure(ids is [2] && writer.Returns == 1, "the next flush must contain only the accepted frame");
    }

    private sealed class FailingWriter : IRpcByteBufferWriter
    {
        private readonly PooledByteBufferWriter _inner = new();
        internal IOException ReadFailure { get; } = new("writer read failed");
        internal IOException CleanupFailure { get; } = new("writer return failed");
        internal int Returns;
        internal string? Fail;
        internal bool FailCleanup;
        public int WrittenCount => Fail == "count" ? throw ReadFailure : _inner.WrittenCount;
        internal Action? OnMemory;
        public ReadOnlyMemory<byte> WrittenMemory
        {
            get
            {
                var callback = OnMemory;
                OnMemory = null;
                callback?.Invoke();
                return Fail == "memory" ? throw ReadFailure : _inner.WrittenMemory;
            }
        }
        public Span<byte> WrittenSpan => Fail == "span" ? throw ReadFailure : _inner.WrittenSpan;
        public int Capacity => _inner.Capacity;
        public void Clear() => _inner.Clear();
        public void Advance(int count) => _inner.Advance(count);
        public Span<byte> GetSpan(int sizeHint = 0) => _inner.GetSpan(sizeHint);
        public Memory<byte> GetMemory(int sizeHint = 0) => _inner.GetMemory(sizeHint);

        public void Dispose()
        {
            Returns++;
            _inner.Dispose();
            if (FailCleanup)
                throw CleanupFailure;
        }
    }

    private static async Task VerifyV4RouteTablePriorityAndVectoredSendAsync()
    {
        // 1. RpcRouteTable<T>: O(1) lookup, dual-generation coexistence, drain/release, and ABA protection.
        var table = new RpcRouteTable<string>(maxSlots: 128);
        var r1 = table.Allocate("handler-v1");
        var r2 = table.Allocate("handler-v2");
        Ensure(r1.IsValid && r2.IsValid && r1 != r2 && table.ActiveRouteCount == 2,
            "dual-generation routes must coexist with distinct generational handles");

        Ensure(table.TryEnterDispatch(r1, out var t1, out var lease1) && t1 == "handler-v1" &&
               table.GetActiveCallCount(r1) == 1,
            "active route dispatch must resolve target and hold an active-call lease");
        Ensure(table.TryEnterDispatch(r2, out var t2, out var lease2) && t2 == "handler-v2" &&
               table.GetActiveCallCount(r2) == 1,
            "second generation must dispatch independently while first generation is active");

        Ensure(table.BeginDrain(r1), "draining an active route must succeed");
        Ensure(!table.TryEnterDispatch(r1, out _, out _),
            "a draining route must reject new calls immediately");
        Ensure(!table.TryRelease(r1),
            "releasing a route with in-flight calls must return false");

        lease1.Dispose();
        Ensure(table.GetActiveCallCount(r1) == 0 && table.TryRelease(r1) && table.ActiveRouteCount == 1,
            "once in-flight calls drain, route release must succeed and decrement active count");

        // Slot reuse ABA guard: R3 reuses R1's slot with a strictly newer generation.
        var r3 = table.Allocate("handler-v3");
        Ensure(r3.SlotIndex == r1.SlotIndex && r3.Generation > r1.Generation,
            "freed route slot must be reused with a strictly higher generation");
        Ensure(!table.TryEnterDispatch(r1, out _, out _),
            "stale generational handle must be rejected after slot reuse (ABA guard)");
        Ensure(table.TryEnterDispatch(r3, out var t3, out var lease3) && t3 == "handler-v3",
            "new generational handle on reused slot must dispatch to new target");
        lease2.Dispose();
        lease3.Dispose();
        table.ClearAll();
        Ensure(table.ActiveRouteCount == 0 && !table.TryEnterDispatch(r3, out _, out _),
            "ClearAll must drop all active routes");

        // 2. RpcFramePriorityClassifier: verify lane assignments and Exp 2 same-lane FIFO invariant.
        Ensure(RpcFramePriorityClassifier.Classify(ProtocolV2FrameType.Ping) == RpcFramePriority.Control &&
               RpcFramePriorityClassifier.Classify(ProtocolV2FrameType.Cancel) == RpcFramePriority.Control &&
               RpcFramePriorityClassifier.Classify(ProtocolV2FrameType.GoAway) == RpcFramePriority.Control &&
               RpcFramePriorityClassifier.Classify(ProtocolV2FrameType.WindowUpdate) == RpcFramePriority.Control &&
               RpcFramePriorityClassifier.Classify(ProtocolV2FrameType.Response) == RpcFramePriority.UnaryResponse &&
               RpcFramePriorityClassifier.Classify(ProtocolV2FrameType.Request) == RpcFramePriority.Request &&
               RpcFramePriorityClassifier.Classify(ProtocolV2FrameType.StreamData) == RpcFramePriority.BulkStream &&
               RpcFramePriorityClassifier.Classify(ProtocolV2FrameType.StreamComplete) == RpcFramePriority.BulkStream,
            "frame priority classification must keep StreamComplete in the BulkStream lane with StreamData");

        // 3. SendPump optional IVectoredWriteTransport zero-copy scatter-gather batching.
        var input = new Pipe();
        var unusedOutput = new Pipe();
        var vectored = new VectoredTestTransport(input.Reader, unusedOutput.Writer);
        using var context = new SharpLinkRuntimeContextBuilder().Build(includeGeneratedAssemblyCatalog: false);
        await using var session = new RpcSession(vectored, RpcSessionTestFixture.ServerOptions(context));
        RpcSessionTestFixture.CompleteHandshake(session);

        var writer = session.RuntimeContext.Buffers.Rent();
        using (writer.BeginPacketScope(ProtocolV2FrameType.Response, ProtocolV2FrameFlags.None, 77))
        {
            var span = writer.GetSpan(4);
            BinaryPrimitives.WriteInt32LittleEndian(span, 0x12345678);
            writer.Advance(4);
        }
        var expectedBytes = writer.WrittenMemory.ToArray();
        await session.SendPacketAndFlushAsync(writer).AsTask().WaitAsync(TimeSpan.FromSeconds(10));

        Ensure(vectored.VectoredCallCount == 1 && vectored.CapturedBytes.SequenceEqual(expectedBytes),
            "SendPump must write directly through IVectoredWriteTransport when implemented");
        Ensure(session.QueuedSendBytes == 0 && !unusedOutput.Reader.TryRead(out _),
            "vectored send must bypass PipeWriter copy and release queued byte charge");

        await input.Writer.CompleteAsync();
        await unusedOutput.Reader.CompleteAsync();
        await unusedOutput.Writer.CompleteAsync();
    }

    private sealed class VectoredTestTransport(PipeReader input, PipeWriter output)
        : ITransportConnection, IVectoredWriteTransport
    {
        private readonly List<byte> _captured = [];
        internal int VectoredCallCount { get; private set; }
        internal byte[] CapturedBytes => [.. _captured];

        public string Id => "vectored-test";
        public PipeReader Input { get; } = input;
        public PipeWriter Output { get; } = output;
        public System.Net.EndPoint? LocalEndPoint => null;
        public System.Net.EndPoint? RemoteEndPoint => null;

        public ValueTask<FlushResult> WriteVectoredAsync(
            ReadOnlyMemory<ReadOnlyMemory<byte>> segments,
            CancellationToken cancellationToken = default)
        {
            VectoredCallCount++;
            var span = segments.Span;
            for (var i = 0; i < span.Length; i++)
                _captured.AddRange(span[i].ToArray());
            return ValueTask.FromResult(new FlushResult(isCanceled: false, isCompleted: false));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static void Ensure(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
