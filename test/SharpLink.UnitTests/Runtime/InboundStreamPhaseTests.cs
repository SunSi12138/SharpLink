namespace SharpLink.UnitTests.Runtime;

[NotInParallel("dispatcher-pool")]
public sealed class InboundStreamPhaseTests
{
    // Warm the same loop shape and trip count that we measure so the first
    // tiered transition is outside the strict synchronous allocation window.
    private const int AllocationIterations = 16384;
    private static readonly ReadOnlySequence<byte> Data = new(new byte[] { 42 });

    [Test]
    [Arguments(31L)]
    [Arguments(32L)]
    public async Task NamedInputsShareOneRoutePerStreamAndConserveLateCredit(long request)
    {
        using var buffers = new SharpLinkBufferWriterPool(new BufferWriterPoolOptions());
        var flow = new StreamFlowController(64, 128, 1024);
        var refunds = new int[8];
        var manager = new StreamManager(new RuntimeConcurrencyOptions(), flow.AcceptReceived,
            (id, stream, size) => refunds[stream] += flow.RecordConsumed(id, stream, size),
            (id, stream) => refunds[stream] += flow.FlushConsumed(id, stream));
        var ids = new ushort[] { 2, 1, 7 };
        var routes = new PreAdmissionStreamDispatcher[8];
        var readers = new IAsyncEnumerator<Item>[8];
        foreach (var id in ids)
        {
            var route = PreAdmissionStreamDispatcher.CreateUnbounded(buffers, Decode, retainUntilLocalCompletion: true);
            routes[id] = route;
            manager.Register(request, id, route);
            Ensure(ReferenceEquals(route.Dispatcher, route) && route.Phase == InboundStreamPhase.PreAdmitted,
                "a reserved input must be its own routing entry");
            Ensure(manager.TryDispatchPreAdmissionCompressed(request, id, Data, id + 5, out var pending),
                "the deferred frame was not routed");
            await pending;
            Ensure(route.RetainedBytesForTests == 1, "retention counts compressed bytes");
        }

        foreach (var id in ids)
        {
            var buffer = PooledAsyncStreamDispatcher<Item>.Rent(default, new Codec());
            manager.Register(request, id, buffer);
            readers[id] = buffer.GetAsyncEnumerator();
            Ensure(routes[id].Phase == InboundStreamPhase.Active && routes[id].RetainedBytesForTests == 0,
                "activation must release raw storage before live delivery");
            await manager.DispatchChunkAsync(request, id, new ReadOnlySequence<byte>(new byte[] { (byte)id }));
            manager.CompletePeerStream(request, id, null);
            Ensure(routes[id].Phase == InboundStreamPhase.Draining && refunds[id] == 0,
                "EOF must leave queued credit outstanding");
        }

        Ensure(flow.RetainedReceiveStreamCount == 3, "unread queues need separate receive states");
        foreach (var id in ids)
        {
            var reader = readers[id];
            Ensure(await reader.MoveNextAsync() && reader.Current.Value == 42, "deferred item missing");
            Ensure(refunds[id] == id + 5, "compressed credit must use the original byte count");
            Ensure(await reader.MoveNextAsync() && reader.Current.Value == id, "wrong live item or sibling");
            Ensure(!await reader.MoveNextAsync() && refunds[id] == id + 6, "EOF or credit was out of order");
            await reader.DisposeAsync();
        }

        manager.AbandonExistingRequestStreams(request, 7);
        foreach (var id in ids)
            Ensure(routes[id].Phase == InboundStreamPhase.Closed && routes[id].IsDetached,
                "both the physical buffer and routing entry must close");
        Ensure(manager.ActiveStreamCount == 0 && flow.RetainedReceiveStreamCount == 0,
            "late consumption leaked a stream");

        PreAdmissionDecodedPayload Decode(ReadOnlySequence<byte> bytes)
        {
            var owner = buffers.Rent(1);
            owner.GetSpan(1)[0] = bytes.FirstSpan[0];
            owner.Advance(1);
            return new PreAdmissionDecodedPayload(new ReadOnlySequence<byte>(owner.WrittenMemory), owner, buffers);
        }
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task PeerCompletionDuringActiveDecodeMustFollowTheAdmittedItem(bool deferred, bool retain)
    {
        using var buffers = new SharpLinkBufferWriterPool(new BufferWriterPoolOptions());
        var flow = new StreamFlowController(8, 8, 64);
        var refunded = 0;
        var manager = new StreamManager(new RuntimeConcurrencyOptions(), flow.AcceptReceived,
            (id, stream, size) => refunded += flow.RecordConsumed(id, stream, size),
            (id, stream) => refunded += flow.FlushConsumed(id, stream));
        if (deferred)
            manager.ReserveUnboundedPreAdmissionStreams(19, 1, buffers, retainUntilLocalCompletion: retain);
        var buffer = PooledAsyncStreamDispatcher<Item>.Rent(default,
            new Codec(() => manager.CompletePeerStream(19, 1, null)));
        manager.Register(19, 1, buffer);
        var reader = buffer.GetAsyncEnumerator();
        await manager.DispatchChunkAsync(19, 1, Data);
        Ensure(refunded == 0, "a terminal racing decode dropped the admitted item");
        Ensure(await reader.MoveNextAsync() && reader.Current.Value == 42, "EOF overtook live data");
        Ensure(!await reader.MoveNextAsync() && refunded == 1, "credit did not follow delivery");
        await reader.DisposeAsync();
        manager.AbandonExistingRequestStreams(19, 1);
        Ensure(manager.ActiveStreamCount == 0 && flow.RetainedReceiveStreamCount == 0,
            "terminal publication leaked a receive state");
    }

    [Test]
    public async Task StaleActivationCannotBindAnotherRentalOfTheSameBuffer()
    {
        using var buffers = new SharpLinkBufferWriterPool(new BufferWriterPoolOptions());
        var route = PreAdmissionStreamDispatcher.CreateUnbounded(buffers);
        var old = PooledAsyncStreamDispatcher<Item>.Rent(default, new Codec());
        var staleReader = new PooledAsyncStreamDispatcher<Item>.Reader(old, old.CapturePhysicalLeaseGeneration());
        Ensure(route.TryBeginAttach(old, out _), "initial activation was not claimed");
        old.Complete(null);
        await old.DisposeAsync();
        var fresh = PooledAsyncStreamDispatcher<Item>.Rent(default, new Codec());
        Ensure(ReferenceEquals(fresh, old), "the test requires physical buffer reuse");
        var rejected = false;
        try { route.FinishAttach(old); }
        catch (InvalidOperationException) { rejected = true; }
        Ensure(rejected && route.Phase == InboundStreamPhase.PreAdmitted,
            "stale activation captured the next rental or closed the original route");

        var manager = new StreamManager();
        manager.Register(7, 1, route);
        manager.Register(8, 1, fresh);
        var refused = 0;
        try { staleReader.Start(default); }
        catch (ObjectDisposedException) { refused++; }
        var reader = fresh.GetAsyncEnumerator();
        manager.AbandonExistingRequestStreams(7, 1);
        manager.CompletePeerStream(7, 1, null);
        await manager.DispatchChunkAsync(8, 1, Data);
        try { await staleReader.MoveNextAsync(); }
        catch (ObjectDisposedException) { refused++; }
        try { _ = staleReader.Current; }
        catch (ObjectDisposedException) { refused++; }
        await staleReader.DisposeAsync();
        Ensure(refused == 3, "the old reader could still start, read or advance another rental");
        manager.CompletePeerStream(8, 1, null);
        Ensure(await reader.MoveNextAsync() && reader.Current.Value == 42 && !await reader.MoveNextAsync(),
            "old generation cleanup reached a new request");
        await reader.DisposeAsync();
        Ensure(manager.ActiveStreamCount == 0, "stale activation leaked routing quota");
    }

    [Test]
    public async Task CapturedIdleConsumerSurvivesSessionRemovalUntilInvocationDrain()
    {
        using var buffers = new SharpLinkBufferWriterPool(new BufferWriterPoolOptions());
        var refunded = 0;
        var manager = new StreamManager(new RuntimeConcurrencyOptions(), null,
            (_, _, size) => refunded += size, null);
        var route = PreAdmissionStreamDispatcher.CreateUnbounded(buffers, retainUntilLocalCompletion: true);
        manager.Register(9, 1, route);
        var consumer = PooledAsyncStreamDispatcher<Item>.Rent(default, new Codec());
        manager.Register(9, 1, consumer);
        await manager.DispatchChunkAsync(9, 1, Data);
        var captured = manager.CaptureInputStreamDrain(9, 1);
        manager.CompleteAll(new OperationCanceledException());
        Ensure(route.IsDetached && route.Phase == InboundStreamPhase.Draining && refunded == 0,
            "session removal must leave the invocation's physical consumer joinable");
        await captured.CompleteAsync();
        await captured.CompleteAsync();
        Ensure(route.Phase == InboundStreamPhase.Closed && refunded == 1,
            "captured disposal lost or duplicated late credit");
    }

    [Test]
    public async Task WarmActiveDispatchAndReadDoNotAllocatePerItem()
    {
        using var buffers = new SharpLinkBufferWriterPool(new BufferWriterPoolOptions());
        var manager = new StreamManager();
        manager.ReserveUnboundedPreAdmissionStreams(41, 1, buffers);
        var consumer = PooledAsyncStreamDispatcher<Item>.Rent(default, new Codec());
        manager.Register(41, 1, consumer);
        var reader = new PooledAsyncStreamDispatcher<Item>.Reader(consumer, consumer.CapturePhysicalLeaseGeneration());
        reader.Start(default);
        RoundTrips(AllocationIterations);
        var before = GC.GetAllocatedBytesForCurrentThread();
        RoundTrips(AllocationIterations);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        manager.CompletePeerStream(41, 1, null);
        await reader.DisposeAsync();
        Ensure(allocated == 0, $"active dispatch and synchronous delivery allocated {allocated} bytes");

        void RoundTrips(int count)
        {
            for (var i = 0; i < count; i++)
            {
                var dispatch = manager.DispatchChunkAsync(41, 1, Data);
                Ensure(dispatch.IsCompletedSuccessfully, "unexpected asynchronous ingress");
                dispatch.GetAwaiter().GetResult();
                var moved = reader.MoveNextAsync();
                Ensure(moved.IsCompletedSuccessfully && moved.GetAwaiter().GetResult() && reader.Current.Value == 42,
                    "unexpected asynchronous or missing item");
            }
        }
    }

    [Test]
    public void WarmCrossStreamWindowUpdatesRecycleTheirQueue()
    {
        var flow = new StreamFlowController(4, 4, 64);
        FlushPairs(AllocationIterations);
        var before = GC.GetAllocatedBytesForCurrentThread();
        FlushPairs(AllocationIterations);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Ensure(allocated == 0, $"cross-stream credit flushing allocated {allocated} bytes");

        void FlushPairs(int count)
        {
            for (var i = 0; i < count; i++)
            {
                flow.AcceptReceived(11, 1, 1);
                flow.AcceptReceived(11, 2, 1);
                Ensure(flow.RecordConsumed(11, 1, 1) == 0, "first update should be batched");
                Ensure(flow.RecordConsumed(11, 2, 1) == 1, "current stream lost credit");
                Ensure(flow.TryTakeConsumedCreditUpdate(out var id, out var stream, out var credit) &&
                    id == 11 && stream == 1 && credit == 1, "sibling credit had the wrong identity");
                Ensure(!flow.TryTakeConsumedCreditUpdate(out _, out _, out _), "duplicated sibling credit");
            }
        }
    }

    private static void Ensure(bool condition, string message)
    {
        if (!condition)
            throw new Exception(message);
    }

    private readonly record struct Item(byte Value);

    private sealed class Codec(Action? beforeDecode = null) : IRpcCodec<Item>
    {
        public Item Deserialize(in ReadOnlySequence<byte> bytes)
        {
            beforeDecode?.Invoke();
            return new Item(bytes.FirstSpan[0]);
        }

        public void Serialize(in Item value, IBufferWriter<byte> writer) => throw new NotSupportedException();
    }
}
