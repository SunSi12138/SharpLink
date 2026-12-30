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
    [Arguments(false, false, false)]
    [Arguments(false, true, false)]
    [Arguments(true, false, false)]
    [Arguments(true, true, false)]
    [Arguments(false, true, true)]
    [Arguments(true, true, true)]
    public async Task PeerEofDuringCreditOrRawReservationMustFollowTheChargedFrame(
        bool retain, bool duringReservation, bool attachDuringReservation)
    {
        using var buffers = new SharpLinkBufferWriterPool(new BufferWriterPoolOptions());
        const long request = 37;
        var charged = 0;
        var refunded = 0;
        var returned = 0;
        var terminals = 0;
        StreamManager manager = null!;
        manager = new StreamManager(new RuntimeConcurrencyOptions(), Accept,
            (_, _, bytes) => refunded += bytes, (_, _) => terminals++);
        var buffer = PooledAsyncStreamDispatcher<Item>.Rent(default, new Codec());
        var route = new PreAdmissionStreamDispatcher(buffers, Reserve, bytes => returned += bytes,
            () => throw new Exception("unexpected capacity failure"), retainUntilLocalCompletion: retain);
        manager.Register(request, 1, route);
        await manager.DispatchChunkAsync(request, 1, Data);
        Ensure(charged == 1 && refunded == 0 && terminals == 1,
            "EOF overtook reservation or the accepted item was refunded before delivery");
        if (!attachDuringReservation)
            manager.Register(request, 1, buffer);
        var reader = buffer.GetAsyncEnumerator();
        Ensure(await reader.MoveNextAsync() && reader.Current.Value == 42, "EOF dropped the last frame");
        Ensure(!await reader.MoveNextAsync() && refunded == 1 && returned == 1,
            "wire and retention credits must each be released exactly once");
        await reader.DisposeAsync();
        manager.AbandonExistingRequestStreams(request, 1);
        Ensure(manager.ActiveStreamCount == 0 && terminals == 1 && route.Phase == InboundStreamPhase.Closed,
            "late cleanup left the original route live or republished EOF");

        void Accept(long id, ushort stream, int bytes)
        {
            charged += bytes;
            if (!duringReservation)
                FinishPeer();
        }

        bool Reserve(int bytes)
        {
            if (duringReservation)
                FinishPeer();
            if (attachDuringReservation)
                manager.Register(request, 1, buffer);
            return true;
        }

        void FinishPeer()
        {
            manager.CompletePeerStream(request, 1, null);
            manager.CompletePeerStream(request, 1, new Exception("duplicate EOF"));
            Ensure(terminals == 0, "the admitted wire operation still owns the route");
            var rejected = false;
            try { _ = manager.DispatchChunkAsync(request, 1, Data); }
            catch (SharpLinkException exception) when (exception.Code == SharpLinkErrorCode.ProtocolViolation)
            {
                rejected = true;
            }
            Ensure(rejected && charged == 1, "deferred EOF must reject late traffic before credit admission");
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task OverlappingWritersCannotEnterTheSameTypedBuffer(bool deferred)
    {
        using var buffers = new SharpLinkBufferWriterPool(new BufferWriterPoolOptions());
        using var resume = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var debit = 0;
        var refund = 0;
        var decoded = 0;
        var manager = new StreamManager(new RuntimeConcurrencyOptions(),
            (_, _, bytes) => Interlocked.Add(ref debit, bytes),
            (_, _, bytes) => Interlocked.Add(ref refund, bytes), null);
        if (deferred)
            manager.ReserveUnboundedPreAdmissionStreams(38, 1, buffers);
        var buffer = PooledAsyncStreamDispatcher<Item>.Rent(default, new Codec(() =>
        {
            if (Interlocked.Increment(ref decoded) != 1)
                return;
            entered.TrySetResult();
            Ensure(resume.Wait(TimeSpan.FromSeconds(10)), "timed out waiting for the overlapping writer");
        }));
        manager.Register(38, 1, buffer);
        var reader = buffer.GetAsyncEnumerator();
        var first = Task.Run(async () => await manager.DispatchChunkAsync(38, 1, Data));
        var rejected = false;
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            try { await manager.DispatchChunkAsync(38, 1, new ReadOnlySequence<byte>(new byte[] { 13, 14 })); }
            catch (InvalidOperationException) { rejected = true; }
        }
        finally
        {
            resume.Set();
            await first.WaitAsync(TimeSpan.FromSeconds(5));
        }
        Ensure(rejected && decoded == 1 && debit == 3 && refund == 2,
            "the second writer must refund only its own frame without entering the codec");
        await manager.DispatchChunkAsync(38, 1, new ReadOnlySequence<byte>(new byte[] { 43 }));
        manager.CompletePeerStream(38, 1, null);
        Ensure(await reader.MoveNextAsync() && reader.Current.Value == 42 &&
            await reader.MoveNextAsync() && reader.Current.Value == 43 && !await reader.MoveNextAsync(),
            "overlap changed the accepted FIFO or left the writer locked");
        await reader.DisposeAsync();
        Ensure(manager.ActiveStreamCount == 0 && debit == 4 && refund == 4,
            "the surviving writer leaked a route or credit");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task OverlapAfterTerminalDecodesAndRefundsWithoutPublishing(bool failDecode)
    {
        var failure = new FormatException("nested decode failed");
        var decoded = 0;
        var refunds = new List<int>();
        PooledAsyncStreamDispatcher<Item> buffer = null!;
        buffer = PooledAsyncStreamDispatcher<Item>.Rent(default, new Codec(() =>
        {
            if (++decoded != 1)
            {
                if (failDecode)
                    throw failure;
                return;
            }

            buffer.Complete(null);
            var observed = false;
            try
            {
                var nested = buffer.DispatchAsync(Data, 7);
                Ensure(nested.IsCompletedSuccessfully, "a terminal decode must not wait for the outer writer");
                nested.GetAwaiter().GetResult();
            }
            catch (FormatException error) when (ReferenceEquals(error, failure)) { observed = true; }
            Ensure(observed == failDecode, "the retiring producer lost its own decode outcome");
        }));
        buffer.SetBytesConsumedCallback((_, _, bytes) => refunds.Add(bytes), 42, 1);
        var reader = buffer.GetAsyncEnumerator();
        await buffer.DispatchAsync(Data, 5);
        Ensure(decoded == 2 && refunds is [7, 5] && !await reader.MoveNextAsync(),
            "a terminal overlap must decode twice, return each debit and publish neither item");
        await reader.DisposeAsync();
        Ensure(refunds.Count == 2, "disposal repeated a terminal refund");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ActivationKeepsOneRouteThroughLateDataCancellationAndPeerHalfClose(bool cancel)
    {
        PooledAsyncStreamDispatcher<Item>.ClearPoolForTests();
        using var buffers = new SharpLinkBufferWriterPool(new BufferWriterPoolOptions());
        using var resume = new ManualResetEventSlim();
        using var stop = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var flow = new StreamFlowController(64, 128, 1024);
        var credit = 0;
        var terminals = 0;
        var decoded = 0;
        var manager = new StreamManager(new RuntimeConcurrencyOptions(), flow.AcceptReceived,
            (id, stream, bytes) => Interlocked.Add(ref credit, flow.RecordConsumed(id, stream, bytes)),
            (id, stream) =>
            {
                Interlocked.Increment(ref terminals);
                Interlocked.Add(ref credit, flow.FlushConsumed(id, stream));
            });
        var route = PreAdmissionStreamDispatcher.CreateUnbounded(buffers, retainUntilLocalCompletion: true);
        manager.Register(40, 1, route);
        using var registration = stop.Token.Register(() => manager.AbandonExistingRequestStreams(40, 1));
        await Write(1);
        await Write(2);
        var buffer = PooledAsyncStreamDispatcher<Item>.Rent(stop.Token, new Codec(() =>
        {
            if (Interlocked.Increment(ref decoded) != 1)
                return;
            entered.TrySetResult();
            Ensure(resume.Wait(TimeSpan.FromSeconds(10)), "replay did not resume");
        }));
        var reader = new PooledAsyncStreamDispatcher<Item>.Reader(buffer, buffer.CapturePhysicalLeaseGeneration());
        reader.Start(default);
        var attach = Task.Run(() => manager.Register(40, 1, buffer));
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Ensure(ReferenceEquals(route.Dispatcher, route) && route.Phase == InboundStreamPhase.Active &&
                manager.ActiveStreamCount == 1, "activation replaced the registered route");
            await Write(3);
            Ensure(decoded == 1 && route.RetainedBytesForTests == 3,
                "live ingress entered the typed writer before raw replay finished");
            if (cancel)
            {
                stop.Cancel();
                await Write(4);
                Ensure(route.Phase == InboundStreamPhase.Draining && route.RetainedBytesForTests == 1,
                    "cancellation must retain only the in-flight raw item");
            }
            manager.CompletePeerStream(40, 1, null);
            Ensure(terminals == 1 && flow.RetainedReceiveStreamCount == 1 && decoded == 1 &&
                PooledAsyncStreamDispatcher<Item>.RetainedCountForTests == 0,
                "peer half-close must preserve the in-flight decoder and credit debt");
        }
        finally
        {
            resume.Set();
            await attach.WaitAsync(TimeSpan.FromSeconds(5));
        }

        if (!cancel)
        {
            for (var i = 1; i <= 3; i++)
                Ensure(await reader.MoveNextAsync() && reader.Current.Value == i, "live input overtook replay");
            Ensure(!await reader.MoveNextAsync(), "EOF must follow the last admitted item");
            await reader.DisposeAsync();
            manager.AbandonExistingRequestStreams(40, 1);
        }
        Ensure(route.Phase == InboundStreamPhase.Closed && route.IsDetached &&
            route.RetainedBytesForTests == 0 && manager.ActiveStreamCount == 0 &&
            decoded == (cancel ? 1 : 3) && credit == (cancel ? 4 : 3) &&
            flow.RetainedReceiveStreamCount == 0 && terminals == 1,
            "the route must release all raw owners, typed items and wire credit exactly once");
        var next = PooledAsyncStreamDispatcher<Item>.Rent(default, new Codec());
        Ensure(ReferenceEquals(next, buffer), "the original typed buffer was not returned");
        await reader.DisposeAsync();
        await next.DispatchAsync(Data);
        next.Complete(null);
        var fresh = next.GetAsyncEnumerator();
        Ensure(await fresh.MoveNextAsync() && fresh.Current.Value == 42 && !await fresh.MoveNextAsync(),
            "the old invocation reached the next generation");
        await fresh.DisposeAsync();

        ValueTask Write(byte item)
            => manager.DispatchChunkAsync(40, 1, new ReadOnlySequence<byte>(new[] { item }));
    }

    [Test]
    public async Task ActiveDecodeReleasesDrainWaiterWithoutClosingAdmission()
    {
        using var buffers = new SharpLinkBufferWriterPool(new BufferWriterPoolOptions());
        var route = PreAdmissionStreamDispatcher.CreateUnbounded(buffers);
        var state = (IStreamDispatchState)route;
        ValueTask drain = default;
        var consumer = PooledAsyncStreamDispatcher<Item>.Rent(default, new Codec(() =>
        {
            drain = state.WaitForDispatchesDrainedAsync();
            Ensure(!drain.IsCompleted, "decode must hold the active operation");
        }));
        var manager = new StreamManager();
        manager.Register(35, 1, route);
        manager.Register(35, 1, consumer);
        var reader = consumer.GetAsyncEnumerator();
        for (var i = 0; i < 2; i++)
        {
            await manager.DispatchChunkAsync(35, 1, Data);
            Ensure(drain.IsCompletedSuccessfully, "last release missed an active drain waiter");
            await drain;
            Ensure(route.Phase == InboundStreamPhase.Active && await reader.MoveNextAsync() &&
                reader.Current.Value == 42, "draining operations closed the route or dropped data");
        }
        manager.CompletePeerStream(35, 1, null);
        Ensure(!await reader.MoveNextAsync(), "missing peer EOF");
        await reader.DisposeAsync();
        Ensure(manager.ActiveStreamCount == 0, "the route was not retired");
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
    [NotInParallel]
    public async Task AtomicCurrentMustRejectAnotherRentalAfterItPublishesData()
    {
        await Verify<int>(11, 12);
        await Verify<WordItem>(new(11), new(12));
        await Verify<PackedItem>(new(13, 0xff00, 14), new(15, 0x00ff, 16));
        await Verify<long>(long.MinValue, long.MaxValue);
        await Verify<string>("first", "second");

        static async Task Verify<T>(T first, T second)
        {
            var buffer = PooledAsyncStreamDispatcher<T>.Rent(default, new ConstantCodec<T>(first));
            var stale = new PooledAsyncStreamDispatcher<T>.Reader(buffer, buffer.CapturePhysicalLeaseGeneration());
            stale.Start(default);
            await buffer.DispatchAsync(Data);
            buffer.Complete(null);
            Ensure(await stale.MoveNextAsync() && EqualityComparer<T>.Default.Equals(first, stale.Current),
                "initial snapshot did not match the first rental");
            await stale.DisposeAsync();

            var next = PooledAsyncStreamDispatcher<T>.Rent(default, new ConstantCodec<T>(second));
            Ensure(ReferenceEquals(buffer, next), "this test requires physical reuse");
            Ensure(EqualityComparer<T>.Default.Equals(next.Current, default!), "the reused slot must start clear");
            var live = new PooledAsyncStreamDispatcher<T>.Reader(next, next.CapturePhysicalLeaseGeneration());
            live.Start(default);
            await next.DispatchAsync(Data);
            next.Complete(null);
            Ensure(await live.MoveNextAsync(), "new generation did not publish its item");
            var rejected = false;
            try { _ = stale.Current; }
            catch (ObjectDisposedException) { rejected = true; }
            Ensure(rejected && EqualityComparer<T>.Default.Equals(second, live.Current),
                "a stale snapshot crossed rentals or disturbed the live value");
            await live.DisposeAsync();
        }
    }

    private readonly record struct WordItem(int Value);

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, Pack = 1)]
    private readonly record struct PackedItem(byte First, ushort Middle, byte Last);

    private readonly record struct WideItem(long First, object Marker, long Last);

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task PinnedWideCurrentSurvivesShutdownBeforeTheCopy(bool abandon)
    {
        PooledAsyncStreamDispatcher<WideItem>.ClearPoolForTests();
        using var buffers = new SharpLinkBufferWriterPool(new BufferWriterPoolOptions());
        var manager = new StreamManager();
        manager.ReserveUnboundedPreAdmissionStreams(39, 1, buffers, retainUntilLocalCompletion: true);
        var original = new WideItem(long.MinValue, new object(), long.MaxValue);
        var codec = new ConstantCodec<WideItem>(original);
        var buffer = PooledAsyncStreamDispatcher<WideItem>.Rent(default, codec);
        manager.Register(39, 1, buffer);
        var reader = new PooledAsyncStreamDispatcher<WideItem>.Reader(buffer, buffer.CapturePhysicalLeaseGeneration());
        reader.Start(default);
        await manager.DispatchChunkAsync(39, 1, Data);
        Ensure(await reader.MoveNextAsync(), "no current value to protect");
        var shutdowns = 0;
        buffer.SetAfterCurrentReaderAcquireForTests(() =>
        {
            // Re-enter shutdown between the validated reader pin and the first
            // load of the struct. Neither disposal nor a rerent may clear it.
            shutdowns++;
            if (abandon)
            {
                manager.AbandonExistingRequestStreams(39, 1);
                manager.CompletePeerStream(39, 1, null);
            }
            else
                manager.CompleteAll(new OperationCanceledException());
            var dispose = reader.DisposeAsync();
            Ensure(dispose.IsCompletedSuccessfully, "a snapshot pin cannot block logical disposal");
            dispose.GetAwaiter().GetResult();
            Ensure(PooledAsyncStreamDispatcher<WideItem>.RetainedCountForTests == 0,
                "physical storage returned before the copy");
        });
        var snapshot = reader.Current;
        Ensure(snapshot == original && shutdowns == 1 && manager.ActiveStreamCount == 0,
            "shutdown cleared the value of an already pinned reader");
        Ensure(PooledAsyncStreamDispatcher<WideItem>.RetainedCountForTests == 1,
            "the final snapshot release must return exactly one rental");
        var next = PooledAsyncStreamDispatcher<WideItem>.Rent(default, codec);
        Ensure(ReferenceEquals(next, buffer) && next.Current == default,
            "the next rental inherited a wide value or its reference");
        next.Complete(null);
        await next.DisposeAsync();
        PooledAsyncStreamDispatcher<WideItem>.ClearPoolForTests();
    }

    private sealed class ConstantCodec<T>(T value) : IRpcCodec<T>
    {
        public T Deserialize(in ReadOnlySequence<byte> bytes) => value;
        public void Serialize(in T item, IBufferWriter<byte> writer) => throw new NotSupportedException();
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
