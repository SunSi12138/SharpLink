using System.Buffers.Binary;
using System.Collections;
using System.Linq;
using System.Reflection;

namespace SharpLink.UnitTests.Runtime;

[NotInParallel("dispatcher-pool")]
public sealed class PooledAsyncStreamDispatcherSegmentPoolTests
{
    private static readonly TimeSpan CoordinationTimeout = TimeSpan.FromSeconds(30);

    [Test]
    public async Task RecycledSegmentsKeepLifoOrderAndLeaveTheFreeChainBeforeReuse()
    {
        PooledAsyncStreamDispatcher<SegmentItem>.ClearPoolForTests();
        var dispatcher = Rent();
        try
        {
            var enumerator = dispatcher.GetAsyncEnumerator();
            await FillAsync(dispatcher, 0, 112);
            var original = ActiveSegments(dispatcher);
            Ensure(original.Length == 3, "112 items must occupy the original 16, 32 and 64 slot segments");
            await ReadAsync(enumerator, 0, 49);

            var free = FreeSegments(dispatcher);
            Ensure(free.Length == 2 && ReferenceEquals(free[0], original[1]) &&
                ReferenceEquals(free[1], original[0]), "crossing two segments must retain LIFO reuse order");
            AssertOwnership(dispatcher);

            await dispatcher.DispatchAsync(Encode(112), Credit(112));
            Ensure(ReferenceEquals(Field(dispatcher, "_producerSegment"), original[1]),
                "the next expansion must take the most recently retired segment");
            AssertNoFreeLink(original[1]);
            await FillAsync(dispatcher, 113, 32);
            Ensure(ReferenceEquals(Field(dispatcher, "_producerSegment"), original[0]),
                "the following expansion must take the remaining segment exactly once");
            AssertNoFreeLink(original[0]);
            Ensure(FreeSegments(dispatcher).Length == 0 && dispatcher.BufferCapacityForTests == 112,
                "two hits must consume the free chain without increasing retained capacity");

            await ReadAsync(enumerator, 49, 96);
            AssertOwnership(dispatcher);
            dispatcher.Complete(exception: null);
            Ensure(!await enumerator.MoveNextAsync(), "the exact item sequence must terminate without a duplicate");
            await enumerator.DisposeAsync();
            AssertCleanRetained(dispatcher);

            for (var lease = 0; lease < 8; lease++)
            {
                var reused = Rent();
                Ensure(ReferenceEquals(dispatcher, reused), "the cleaned dispatcher must be reusable on every lease");
                enumerator = reused.GetAsyncEnumerator();
                await FillAsync(reused, lease * 112, 112);
                await ReadAsync(enumerator, lease * 112, 112);
                Ensure(reused.BufferCapacityForTests == 112, "repeated warmed reuse must not lose free segments");
                AssertOwnership(reused);
                reused.Complete(exception: null);
                await enumerator.DisposeAsync();
                AssertCleanRetained(reused);
            }
        }
        finally
        {
            dispatcher.Complete(exception: null);
            await dispatcher.DisposeAsync();
            PooledAsyncStreamDispatcher<SegmentItem>.ClearPoolForTests();
        }
    }

    [Test]
    public async Task GrowthBoundariesRetainAtMost256SlotsAndShrinkLargerBuffers()
    {
        // Include exact segment boundaries, both sides of the retention threshold, and the
        // maximum accepted item count. These are the existing capacity policy, not new limits.
        (int Items, int Capacity)[] cases =
        [
            (16, 16), (17, 48), (32, 48), (33, 48), (48, 48), (49, 112),
            (112, 112), (113, 240), (240, 240), (241, 256), (256, 256),
            (257, 288), (4096, 4320)
        ];

        foreach (var sample in cases)
        {
            PooledAsyncStreamDispatcher<SegmentItem>.ClearPoolForTests();
            var dispatcher = Rent();
            try
            {
                await FillAsync(dispatcher, 0, sample.Items);
                Ensure(dispatcher.BufferCapacityForTests == sample.Capacity,
                    $"unexpected receive capacity at {sample.Items} buffered items");
                var oldSegments = AssertOwnership(dispatcher);
                dispatcher.Complete(exception: null);
                await dispatcher.DisposeAsync();

                var expectedRetained = sample.Capacity > 256 ? 16 : sample.Capacity;
                Ensure(dispatcher.BufferCapacityForTests == expectedRetained,
                    $"unexpected retained capacity after disposing {sample.Items} items");
                AssertCleanRetained(dispatcher);
                foreach (var segment in oldSegments)
                    AssertClearedArrays(segment);
                if (sample.Capacity > 256)
                {
                    foreach (var segment in oldSegments)
                        AssertNoFreeLink(segment);
                    Ensure(FreeSegments(dispatcher).Length == 0,
                        "shrinking must drop every old free segment");
                    Ensure(!oldSegments.Contains(Field(dispatcher, "_consumerSegment")),
                        "shrinking must replace the active segment with the initial-size segment");
                }
            }
            finally
            {
                dispatcher.Complete(exception: null);
                await dispatcher.DisposeAsync();
                PooledAsyncStreamDispatcher<SegmentItem>.ClearPoolForTests();
            }
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Item4097IsRejectedAndEveryAcceptedOrRejectedByteIsCreditedOnce(bool wrap)
    {
        PooledAsyncStreamDispatcher<SegmentItem>.ClearPoolForTests();
        var dispatcher = Rent();
        if (wrap)
        {
            // Place both cursors just before wrap while this rental is still empty.
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            dispatcher.GetType().GetField("_reservedItems", flags)!.SetValue(dispatcher, uint.MaxValue - 31);
            dispatcher.GetType().GetField("_consumedItems", flags)!.SetValue(dispatcher, uint.MaxValue - 31);
        }
        var credited = 0;
        var creditEvents = 0;
        dispatcher.SetBytesConsumedCallback((requestId, streamId, bytes) =>
        {
            Ensure(requestId == 71 && streamId == 3, "receive credit must retain its stream identity");
            Interlocked.Add(ref credited, bytes);
            Interlocked.Increment(ref creditEvents);
        }, 71, 3);
        try
        {
            var enumerator = dispatcher.GetAsyncEnumerator();
            await FillAsync(dispatcher, 0, 4096);
            Ensure(Volatile.Read(ref credited) == 0, "buffering accepted items must not return credit early");
            await dispatcher.DispatchAsync(Encode(4096), Credit(4096));
            Ensure(Volatile.Read(ref credited) == Credit(4096), "the rejected item must return only its own credit");
            await ReadAsync(enumerator, 0, 4096);
            var failure = await CaptureFailureAsync(enumerator.MoveNextAsync().AsTask());
            Ensure(failure is SharpLinkException { Code: SharpLinkErrorCode.ResourceExhausted },
                "4097 buffered items must preserve the existing capacity failure");
            var expected = Enumerable.Range(0, 4097).Sum(Credit);
            Ensure(Volatile.Read(ref credited) == expected && Volatile.Read(ref creditEvents) == 4097,
                "accepted and rejected byte counts and individual returns must reconcile exactly");
            await enumerator.DisposeAsync();
            await dispatcher.DisposeAsync();
            Ensure(Volatile.Read(ref credited) == expected && Volatile.Read(ref creditEvents) == 4097,
                "repeated disposal must not return credit again");
            Ensure(dispatcher.BufferCapacityForTests == 16, "an overflowed large buffer must retain the original shrink policy");
            AssertCleanRetained(dispatcher);
        }
        finally
        {
            dispatcher.Complete(exception: null);
            await dispatcher.DisposeAsync();
            PooledAsyncStreamDispatcher<SegmentItem>.ClearPoolForTests();
        }
    }

    [Test]
    public async Task ConcurrentProducerAndConsumerKeepEverySegmentAndItemExclusivelyOwned()
    {
        PooledAsyncStreamDispatcher<SegmentItem>.ClearPoolForTests();
        var dispatcher = Rent();
        using var stop = new CancellationTokenSource(CoordinationTimeout);
        using var slots = new SemaphoreSlim(64, 64);
        const int rounds = 128;
        const int batch = 64;
        var credited = 0;
        var creditEvents = 0;
        Task? producer = null;
        Task? consumer = null;
        Barrier? checkpoint = null;
        try
        {
            var enumerator = dispatcher.GetAsyncEnumerator();
            await FillAsync(dispatcher, 0, 256);
            await ReadAsync(enumerator, 0, 256);
            Ensure(dispatcher.BufferCapacityForTests == 256, "the concurrent test must begin with a warmed retained working set");
            var retained = AssertOwnership(dispatcher).ToHashSet(ReferenceEqualityComparer.Instance);
            dispatcher.SetBytesConsumedCallback((requestId, streamId, bytes) =>
            {
                Ensure(requestId == 72 && streamId == 4, "concurrent credit must retain its stream identity");
                Interlocked.Add(ref credited, bytes);
                Interlocked.Increment(ref creditEvents);
            }, 72, 4);
            checkpoint = new Barrier(2, _ =>
            {
                var segments = AssertOwnership(dispatcher);
                Ensure(dispatcher.BufferCapacityForTests == 256 && retained.SetEquals(segments),
                    "quiescent checkpoints must retain exactly the warmed segments without duplicate ownership or growth");
            });

            producer = LongRunningTestWorker.Run(() =>
            {
                try
                {
                    for (var round = 0; round < rounds; round++)
                    {
                        for (var item = 0; item < batch; item++)
                        {
                            slots.Wait(stop.Token);
                            var value = round * batch + item;
                            dispatcher.DispatchAsync(Encode(value), Credit(value)).GetAwaiter().GetResult();
                        }
                        checkpoint.SignalAndWait(stop.Token);
                    }
                }
                catch (Exception exception)
                {
                    stop.Cancel();
                    dispatcher.Complete(exception);
                    throw;
                }
            });
            consumer = LongRunningTestWorker.Run(() =>
            {
                try
                {
                    for (var round = 0; round < rounds; round++)
                    {
                        for (var item = 0; item < batch; item++)
                        {
                            var move = enumerator.MoveNextAsync();
                            var available = move.IsCompleted
                                ? move.GetAwaiter().GetResult()
                                : move.AsTask().WaitAsync(stop.Token).GetAwaiter().GetResult();
                            Ensure(available && enumerator.Current.Value == round * batch + item,
                                "concurrent recycling must preserve exact ordering and never duplicate or overwrite an item");
                            slots.Release();
                        }
                        checkpoint.SignalAndWait(stop.Token);
                    }
                }
                catch (Exception exception)
                {
                    stop.Cancel();
                    dispatcher.Complete(exception);
                    throw;
                }
            });
            await Task.WhenAll(producer, consumer).WaitAsync(CoordinationTimeout);
            Ensure(Volatile.Read(ref credited) == Enumerable.Range(0, rounds * batch).Sum(Credit) &&
                Volatile.Read(ref creditEvents) == rounds * batch,
                "cross-thread byte credit must reconcile with every delivered item");
            dispatcher.Complete(exception: null);
            Ensure(!await enumerator.MoveNextAsync(), "all concurrent items must be consumed before termination");
            await enumerator.DisposeAsync();
            AssertCleanRetained(dispatcher);
        }
        finally
        {
            stop.Cancel();
            dispatcher.Complete(exception: null);
            if (producer is not null)
                await LongRunningTestWorker.JoinAsync(producer, CoordinationTimeout);
            if (consumer is not null)
                await LongRunningTestWorker.JoinAsync(consumer, CoordinationTimeout);
            checkpoint?.Dispose();
            await dispatcher.DisposeAsync();
            PooledAsyncStreamDispatcher<SegmentItem>.ClearPoolForTests();
        }
    }

    [Test]
    public async Task CapturingPhysicalCloseDoesNotAllocateAndClosesOnlyOnce()
    {
        var owner = new CountingOwner();
        var dispatcher = Rent(owner);
        try
        {
            _ = dispatcher.CapturePhysicalLease();
            var before = GC.GetAllocatedBytesForCurrentThread();
            var lease = dispatcher.CapturePhysicalLease();
            var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            Ensure(bytes == 0 && lease.IsPresent, $"capturing a dispatcher lease allocated {bytes} bytes");
            dispatcher.Complete(exception: null);
            await lease.CloseAsync();
            await lease.CloseAsync();
            Ensure(owner.Count == 1, "repeated lease close must release its physical owner once");
        }
        finally
        {
            await dispatcher.DisposeAsync();
            PooledAsyncStreamDispatcher<SegmentItem>.ClearPoolForTests();
        }
    }

    [Test]
    public async Task LocalAbortRecyclesSegmentsButKeepsPhysicalOwnershipUntilEveryRetentionExits()
    {
        PooledAsyncStreamDispatcher<SegmentItem>.ClearPoolForTests();
        var owner = new CountingOwner();
        var dispatcher = Rent(owner);
        var registration = dispatcher.RetainForRegistration();
        var oldLease = dispatcher.CapturePhysicalLease();
        Func<ValueTask> legacyClose = dispatcher.CapturePhysicalLeaseClose();
        var abort = (IStreamLocalAbortDispatcher)dispatcher;
        var registrationReleased = false;
        var credited = 0;
        dispatcher.SetBytesConsumedCallback((_, _, bytes) => Interlocked.Add(ref credited, bytes), 73, 5);
        try
        {
            var enumerator = dispatcher.GetAsyncEnumerator();
            await FillAsync(dispatcher, 0, 113);
            await ReadAsync(enumerator, 0, 49);
            Ensure(FreeSegments(dispatcher).Length == 2, "the abort test must start with already recycled segments");
            abort.CompleteLocalAbort(new SharpLinkException(SharpLinkErrorCode.DeadlineExceeded, "segment regression terminal"));
            await enumerator.DisposeAsync();
            var expectedCredit = Enumerable.Range(0, 113).Sum(Credit);
            Ensure(Volatile.Read(ref credited) == expectedCredit, "early disposal must drain all remaining segment byte counts once");
            Ensure(owner.Count == 0 && PooledAsyncStreamDispatcher<SegmentItem>.RetainedCountForTests == 0,
                "buffer retirement alone must not release physical ownership or publish the dispatcher to the pool");
            abort.RetireLocalAbortBuffer();
            abort.RetireLocalAbortBuffer();
            Ensure(owner.Count == 0 && Volatile.Read(ref credited) == expectedCredit,
                "repeated abort retirement must neither duplicate credit nor bypass registration retention");

            registrationReleased = true;
            dispatcher.ReleaseRegistrationRetention(registration);
            Ensure(owner.Count == 1 && PooledAsyncStreamDispatcher<SegmentItem>.RetainedCountForTests == 1,
                "the last physical retention must release the owner and publish one reusable dispatcher");
            AssertCleanRetained(dispatcher);
            var nextOwner = new CountingOwner();
            var reused = Rent(nextOwner);
            Ensure(ReferenceEquals(dispatcher, reused) && reused.BufferCapacityForTests == 240,
                "the next lease must keep the cleaned below-threshold working set");
            enumerator = reused.GetAsyncEnumerator();
            await FillAsync(reused, 500, 65);
            await oldLease.CloseAsync();
            await legacyClose();
            Ensure(nextOwner.Count == 0, "a captured old-generation close must not release the new physical owner");
            await ReadAsync(enumerator, 500, 65);
            reused.Complete(exception: null);
            await enumerator.DisposeAsync();
            Ensure(nextOwner.Count == 1 && owner.Count == 1 && Volatile.Read(ref credited) == expectedCredit,
                "re-rent must keep old and new physical ownership and credit separate");
            AssertCleanRetained(reused);
        }
        finally
        {
            if (!registrationReleased)
            {
                abort.RetireLocalAbortBuffer();
                dispatcher.ReleaseRegistrationRetention(registration);
            }
            dispatcher.Complete(exception: null);
            await dispatcher.DisposeAsync();
            PooledAsyncStreamDispatcher<SegmentItem>.ClearPoolForTests();
        }
    }

    [Test]
    public async Task ThrowingAbandonmentCleanupStillClearsSegmentsAndReturnsOnlyOnce()
    {
        PooledAsyncStreamDispatcher<SegmentItem>.ClearPoolForTests();
        var owner = new CountingOwner();
        var dispatcher = Rent(owner);
        var expectedFailure = new InvalidOperationException("segment cleanup regression");
        var credited = 0;
        dispatcher.SetBytesConsumedCallback((_, _, bytes) => Interlocked.Add(ref credited, bytes), 74, 6);
        dispatcher.SetConsumerAbandonedCallback(_ => throw expectedFailure, 74);
        try
        {
            var enumerator = dispatcher.GetAsyncEnumerator();
            await FillAsync(dispatcher, 0, 145);
            await ReadAsync(enumerator, 0, 49);
            var failure = await CaptureFailureAsync(() => dispatcher.DisposeAsync());
            Ensure(ReferenceEquals(failure, expectedFailure), "cleanup must preserve the original callback exception");
            var expectedCredit = Enumerable.Range(0, 145).Sum(Credit);
            Ensure(owner.Count == 1 && Volatile.Read(ref credited) == expectedCredit,
                "throwing abandonment cleanup must still release the physical owner after exact buffer credit");
            Ensure(PooledAsyncStreamDispatcher<SegmentItem>.RetainedCountForTests == 1,
                "cleanup failure must publish one cleaned dispatcher rather than duplicate or strand it");
            AssertCleanRetained(dispatcher);
            await dispatcher.DisposeAsync();
            Ensure(owner.Count == 1 && Volatile.Read(ref credited) == expectedCredit &&
                PooledAsyncStreamDispatcher<SegmentItem>.RetainedCountForTests == 1,
                "repeat disposal after cleanup failure must leave owner, credit and pool count unchanged");
        }
        finally
        {
            dispatcher.Complete(exception: null);
            await dispatcher.DisposeAsync();
            PooledAsyncStreamDispatcher<SegmentItem>.ClearPoolForTests();
        }
    }

    private static PooledAsyncStreamDispatcher<SegmentItem> Rent(IDisposable? owner = null)
        => PooledAsyncStreamDispatcher<SegmentItem>.Rent(default, SegmentItemCodec.Instance, false, owner);

    private static async Task FillAsync(PooledAsyncStreamDispatcher<SegmentItem> dispatcher, int first, int count)
    {
        for (var item = first; item < first + count; item++)
            await dispatcher.DispatchAsync(Encode(item), Credit(item));
    }

    private static async Task ReadAsync(IAsyncEnumerator<SegmentItem> enumerator, int first, int count)
    {
        for (var item = first; item < first + count; item++)
            Ensure(await enumerator.MoveNextAsync() && enumerator.Current.Value == item,
                $"expected item {item} exactly once in stream order");
    }

    private static int Credit(int item) => item % 7 + 1;

    private static ReadOnlySequence<byte> Encode(int item)
    {
        var bytes = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, item);
        return new ReadOnlySequence<byte>(bytes);
    }

    // Reflection is used only in correctness tests at quiescent boundaries, never in a measured
    // allocation loop. Supporting both shapes lets the same tests run against the control tree.
    private static object[] FreeSegments(PooledAsyncStreamDispatcher<SegmentItem> dispatcher)
    {
        var root = Field(dispatcher, "_freeSegments");
        var result = new List<object>();
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        if (root is IEnumerable enumerable)
        {
            foreach (var segment in enumerable)
            {
                Ensure(segment is not null && seen.Add(segment), "a free segment must not appear twice");
                result.Add(segment!);
            }
        }
        else
        {
            while (root is not null)
            {
                Ensure(seen.Add(root), "the intrusive free chain must not contain a cycle or duplicate");
                result.Add(root);
                root = Field(root, "FreeNext");
            }
        }
        return result.ToArray();
    }

    private static object[] ActiveSegments(PooledAsyncStreamDispatcher<SegmentItem> dispatcher)
    {
        var next = Field(dispatcher, "_consumerSegment");
        var result = new List<object>();
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        while (next is not null)
        {
            Ensure(seen.Add(next), "the active segment chain must not contain a cycle or duplicate");
            result.Add(next);
            AssertNoFreeLink(next);
            next = Field(next, "Next");
        }
        Ensure(result.Count != 0 && ReferenceEquals(result[^1], Field(dispatcher, "_producerSegment")),
            "the producer must exclusively own the last active segment");
        return result.ToArray();
    }

    private static object[] AssertOwnership(PooledAsyncStreamDispatcher<SegmentItem> dispatcher)
    {
        var active = ActiveSegments(dispatcher);
        var free = FreeSegments(dispatcher);
        var seen = active.ToHashSet(ReferenceEqualityComparer.Instance);
        foreach (var segment in free)
        {
            Ensure(seen.Add(segment), "an active segment must never also be available for another rent");
            Ensure(Field(segment, "Next") is null && (int)Field(segment, "Published")! == 0,
                "a free segment must be detached and unpublished before it can be reused");
            AssertClearedArrays(segment);
        }
        var all = active.Concat(free).ToArray();
        Ensure(all.Sum(segment => ((Array)Field(segment, "Items")!).Length) == dispatcher.BufferCapacityForTests,
            "active plus free capacity must reconcile without a lost or duplicate segment");
        return all;
    }

    private static void AssertCleanRetained(PooledAsyncStreamDispatcher<SegmentItem> dispatcher)
    {
        Ensure(!dispatcher.HasRetainedReferencesForTests, "the pooled dispatcher must clear items, callbacks and physical owners");
        foreach (var segment in AssertOwnership(dispatcher))
        {
            AssertClearedArrays(segment);
            Ensure((int)Field(segment, "Published")! == 0 && Field(segment, "Next") is null,
                "retained segments must reset active publication metadata");
        }
    }

    private static void AssertClearedArrays(object segment)
    {
        Ensure(((SegmentItem?[])Field(segment, "Items")!).All(item => item is null),
            "a retired segment must not retain a decoded reference");
        Ensure(((int[])Field(segment, "EncodedByteCounts")!).All(bytes => bytes == 0),
            "a retired segment must not retain byte credit from an old item");
    }

    private static void AssertNoFreeLink(object segment)
    {
        var field = segment.GetType().GetField("FreeNext", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        Ensure(field is null || field.GetValue(segment) is null,
            "a segment removed from the free chain must not retain a free link while active");
    }

    private static object? Field(object owner, string name)
        => (owner.GetType().GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"missing test field {name}")).GetValue(owner);

    private static async Task<Exception> CaptureFailureAsync(Task task)
    {
        try
        {
            await task;
        }
        catch (Exception exception)
        {
            return exception;
        }
        throw new InvalidOperationException("expected a failure");
    }

    private static async Task<Exception> CaptureFailureAsync(Func<ValueTask> operation)
    {
        try
        {
            await operation();
        }
        catch (Exception exception)
        {
            return exception;
        }
        throw new InvalidOperationException("expected a failure");
    }

    private static void Ensure(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private sealed record SegmentItem(int Value);

    private sealed class SegmentItemCodec : IRpcCodec<SegmentItem>
    {
        internal static readonly SegmentItemCodec Instance = new();

        public void Serialize(in SegmentItem value, IBufferWriter<byte> buffer)
        {
            BinaryPrimitives.WriteInt32LittleEndian(buffer.GetSpan(sizeof(int)), value.Value);
            buffer.Advance(sizeof(int));
        }

        public SegmentItem Deserialize(in ReadOnlySequence<byte> buffer)
            => new(BinaryPrimitives.ReadInt32LittleEndian(buffer.FirstSpan));
    }

    private sealed class CountingOwner : IDisposable
    {
        private int _count;
        internal int Count => Volatile.Read(ref _count);
        public void Dispose() => Interlocked.Increment(ref _count);
    }
}
