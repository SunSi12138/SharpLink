using System.Collections.Concurrent;
using System.Linq.Expressions;
using System.Reflection;

namespace SharpLink.UnitTests.Runtime;

// These pools are process-wide. Keep allocation/capacity checks isolated from
// other shared-memory tests, while exercising concurrency explicitly below.
[NotInParallel]
public sealed class SharedMemorySegmentPoolTests
{
    private const int Capacity = 256;

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public void WarmRentAndReturnDoNotAllocate(bool staging)
    {
        var pool = new SegmentPoolAccess(staging);
        for (var index = 0; index < 100_000; index++)
            pool.Return(pool.Rent(256));

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var index = 0; index < 10_000; index++)
            pool.Return(pool.Rent(256));
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Require(allocated == 0, $"The warmed segment rent/return path allocated {allocated} bytes.");
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public void FullPoolDiscardsExcessAndClearsSlotsOnRent(bool staging)
    {
        var pool = new SegmentPoolAccess(staging);
        var first = new object[Capacity + 17];
        for (var index = 0; index < first.Length; index++)
            first[index] = pool.Rent(256);

        try
        {
            Require(new HashSet<object>(first).Count == first.Length,
                "The same segment was rented to two live owners.");
            pool.RequireRetainedCount(0);
        }
        finally
        {
            foreach (var segment in first)
                pool.Return(segment);
        }

        pool.RequireRetainedCount(Capacity);
        var expected = new HashSet<object>(first.AsSpan(0, Capacity).ToArray());
        var allReturned = new HashSet<object>(first);
        var second = new List<object>(Capacity + 1);
        try
        {
            for (var index = 0; index < Capacity; index++)
            {
                var segment = pool.Rent(256);
                second.Add(segment);
                Require(expected.Remove(segment), "An excess or already-rented segment was reused.");
                pool.RequireRetainedCount(Capacity - index - 1);
            }

            var miss = pool.Rent(256);
            second.Add(miss);
            Require(!allReturned.Contains(miss), "An empty pool reused an excess or live segment.");
            pool.RequireRetainedCount(0);
        }
        finally
        {
            foreach (var segment in second)
                pool.Return(segment);
        }
        pool.RequireRetainedCount(Capacity);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public void DisposedOwnersClearSegmentsAndDoNotReturnThemTwice(bool staging)
    {
        var pool = new SegmentPoolAccess(staging);
        var held = new object[Capacity];
        for (var index = 0; index < held.Length; index++)
            held[index] = pool.Rent(256);

        object? owner = null;
        object? reused = null;
        object? next = null;
        try
        {
            owner = pool.CreatePopulatedOwner();
            var first = pool.FirstSegment(owner);
            var last = pool.LastSegment(owner);
            Require(!ReferenceEquals(first, last), "The owner did not contain multiple segments.");
            pool.ReturnOwner(owner);
            pool.RequireReleased(first);
            pool.RequireReleased(last);
            pool.RequireRetainedCount(staging ? 1 : 2);
            if (staging)
                pool.RequireHeadRetainedExactlyOnce(first);

            reused = pool.Rent(256);
            var returned = new HashSet<object> { last };
            if (!staging)
                returned.Add(first);
            Require(returned.Remove(reused), "A just-returned segment was not retained.");
            var activeBuffer = pool.Buffer(reused);
            activeBuffer[0] = 0x7b;
            pool.ReturnOwner(owner);
            Require(ReferenceEquals(activeBuffer, pool.Buffer(reused)) && activeBuffer[0] == 0x7b,
                "A repeated owner disposal released a segment belonging to a new owner.");
            if (staging)
            {
                pool.RequireHeadRetainedExactlyOnce(first);
                pool.RequireRetainedCount(0);
            }
            else
            {
                pool.RequireRetainedCount(1);
                next = pool.Rent(256);
                Require(returned.Remove(next), "Repeated disposal duplicated the reused segment.");
            }
        }
        finally
        {
            if (owner is not null)
                pool.ReturnOwner(owner);
            if (reused is not null)
                pool.Return(reused);
            if (next is not null)
                pool.Return(next);
            foreach (var segment in held)
                pool.Return(segment);
        }
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public void ConcurrentRentAndReturnKeepLiveSegmentsDistinct(bool staging)
    {
        const int workerCount = 8;
        var pool = new SegmentPoolAccess(staging);
        var active = new ConcurrentDictionary<object, int>();
        var failures = new Exception?[workerCount];
        var workers = new Thread[workerCount];
        using var start = new Barrier(workerCount);
        for (var worker = 0; worker < workers.Length; worker++)
        {
            var workerId = worker;
            workers[worker] = new Thread(() =>
            {
                try
                {
                    Require(start.SignalAndWait(TimeSpan.FromSeconds(10)), "Pool workers did not start together.");
                    for (var index = 0; index < 2_048; index++)
                    {
                        var segment = pool.Rent(256);
                        Require(active.TryAdd(segment, workerId), "A segment was rented to two concurrent owners.");
                        try
                        {
                            var buffer = pool.Buffer(segment);
                            buffer[0] = (byte)workerId;
                            Thread.SpinWait(24);
                            Require(ReferenceEquals(buffer, pool.Buffer(segment)) && buffer[0] == workerId,
                                "A live segment's buffer changed before it was returned.");
                        }
                        finally
                        {
                            Require(active.TryRemove(segment, out var actualOwner) && actualOwner == workerId,
                                "The live segment owner changed.");
                            pool.Return(segment);
                        }
                    }
                }
                catch (Exception error)
                {
                    failures[workerId] = error;
                }
            })
            { IsBackground = true };
            workers[worker].Start();
        }

        foreach (var worker in workers)
            Require(worker.Join(TimeSpan.FromSeconds(20)), "A pool worker did not finish.");
        foreach (var failure in failures)
        {
            if (failure is not null)
                throw new InvalidOperationException("Concurrent segment pool worker failed.", failure);
        }
        Require(active.IsEmpty, "The concurrent test left an active segment owner.");
        pool.RequireValidRetainedSlots();
    }

    [Test]
    public void AnEmptyHomeSlotReusesASegmentReturnedByAnotherThread()
    {
        var pool = new SharedMemorySegmentPool<object>(Capacity);
        var seed = new object();
        pool.Return(seed);
        var home = Environment.CurrentManagedThreadId & (Capacity - 1);
        object? borrowed = null;
        Exception? failure = null;
        Thread? worker = null;
        for (var attempt = 0; attempt < Capacity; attempt++)
        {
            var candidate = new Thread(() =>
            {
                try
                {
                    borrowed = pool.TryRent();
                    Require(ReferenceEquals(borrowed, seed), "An empty home slot hid the only idle segment.");
                    pool.Return(borrowed!);
                }
                catch (Exception error)
                {
                    failure = error;
                }
            })
            { IsBackground = true };
            if ((candidate.ManagedThreadId & (Capacity - 1)) == home)
                continue;
            worker = candidate;
            break;
        }

        Require(worker is not null, "Could not create a worker with a different home slot.");
        worker!.Start();
        Require(worker.Join(TimeSpan.FromSeconds(5)), "Cross-thread pool access did not finish.");
        if (failure is not null)
            throw new InvalidOperationException("Cross-thread pool access failed.", failure);
        Require(ReferenceEquals(pool.TryRent(), seed), "A cross-thread return was not available to the original thread.");
        Require(pool.TryRent() is null, "The same segment was retained in multiple slots.");
    }

    private sealed class SegmentPoolAccess
    {
        private const BindingFlags Static = BindingFlags.NonPublic | BindingFlags.Static;
        private const BindingFlags Instance = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        private readonly Type _ownerType;
        private readonly Type _segmentType;
        private readonly bool _staging;

        internal SegmentPoolAccess(bool staging)
        {
            _staging = staging;
            _ownerType = (staging ? typeof(SharedMemoryPipeReader) : typeof(SharedMemoryPipeWriter))
                .GetNestedType(staging ? "PooledReadBuffer" : "PooledSpillBuffer", BindingFlags.NonPublic)!;
            _segmentType = staging
                ? typeof(SharedMemoryPipeReader).GetNestedType("StagingSegment", BindingFlags.NonPublic)!
                : _ownerType.GetNestedType("SpillSegment", BindingFlags.NonPublic)!;

            // Compile once outside measurement. Reflection.Invoke would add argument
            // arrays and value boxing to every measured rent/return operation.
            var capacity = Expression.Parameter(typeof(int), "capacity");
            var rent = _ownerType.GetMethod("RentSegment", Static)!;
            var call = staging
                ? Expression.Call(rent, capacity, Expression.Constant(123L))
                : Expression.Call(rent, capacity);
            Rent = Expression.Lambda<Func<int, object>>(Expression.Convert(call, typeof(object)), capacity).Compile();
            var segment = Expression.Parameter(typeof(object), "segment");
            Return = Expression.Lambda<Action<object>>(
                Expression.Call(_ownerType.GetMethod("ReturnSegment", Static)!, Expression.Convert(segment, _segmentType)),
                segment).Compile();
        }

        internal Func<int, object> Rent { get; }
        internal Action<object> Return { get; }

        internal byte[] Buffer(object segment)
            => (byte[])_segmentType.GetField("_buffer", Instance)!.GetValue(segment)!;

        internal object FirstSegment(object owner)
            => _ownerType.GetField("_first", Instance)!.GetValue(owner)!;

        internal object LastSegment(object owner)
            => _ownerType.GetField("_last", Instance)!.GetValue(owner)!;

        internal object CreatePopulatedOwner()
        {
            var owner = _staging
                ? _ownerType.GetMethod("Rent", Static)!.Invoke(null, [256])!
                : Activator.CreateInstance(_ownerType, nonPublic: true)!;
            if (_staging)
            {
                var append = _ownerType.GetMethod("Append", [typeof(ReadOnlySequence<byte>)])!
                    .CreateDelegate<Action<ReadOnlySequence<byte>>>(owner);
                var bytes = new byte[256];
                bytes.AsSpan().Fill(0x51);
                append(new ReadOnlySequence<byte>(bytes));
                // ArrayPool only promises at least the requested capacity.
                // Append enough to require a second segment even if it over-rents.
                append(new ReadOnlySequence<byte>(new byte[Buffer(FirstSegment(owner)).Length]));
            }
            else
            {
                var getMemory = _ownerType.GetMethod("GetMemory")!.CreateDelegate<Func<int, Memory<byte>>>(owner);
                var advance = _ownerType.GetMethod("Advance")!.CreateDelegate<Action<int>>(owner);
                var memory = getMemory(256);
                memory.Span.Fill(0x51);
                advance(memory.Length);
                memory = getMemory(256);
                memory.Span.Fill(0x72);
                advance(memory.Length);
            }
            return owner;
        }

        internal void ReturnOwner(object owner)
        {
            if (_staging)
                _ownerType.GetMethod("Return", Instance)!.Invoke(owner, null);
            else
                ((IDisposable)owner).Dispose();
        }

        internal void RequireHeadRetainedExactlyOnce(object head)
        {
            var pool = _ownerType.GetField("HeadPool", Static)!.GetValue(null)!;
            var slots = (Array)pool.GetType().GetField("_slots", Instance)!.GetValue(pool)!;
            Require(slots.Length == 32, "The staging heads are not bounded.");
            var occurrences = 0;
            foreach (var retained in slots)
            {
                if (ReferenceEquals(retained, head))
                    occurrences++;
            }
            Require(occurrences == 1, "The head must be returned empty exactly once.");
        }

        internal void RequireReleased(object segment)
        {
            Require(Buffer(segment).Length == 0, "A retained segment still owns its byte buffer.");
            if (_staging)
            {
                var sequence = (ReadOnlySequenceSegment<byte>)segment;
                Require(sequence.Memory.IsEmpty && sequence.Next is null && sequence.RunningIndex == 0,
                    "A retained staging segment still references live sequence data.");
                Require((int)_segmentType.GetField("_written", Instance)!.GetValue(segment)! == 0,
                    "A retained staging segment kept its write offset.");
            }
            else
            {
                Require((int)_segmentType.GetProperty("WrittenCount")!.GetValue(segment)! == 0 &&
                    _segmentType.GetProperty("Next")!.GetValue(segment) is null,
                    "A retained spill segment kept its write offset or next segment.");
            }
        }

        internal void RequireRetainedCount(int expected)
        {
            Require(RequireValidRetainedSlots() == expected,
                "The retained segment count did not match the owned/returned segments.");
        }

        internal int RequireValidRetainedSlots()
        {
            var pool = _ownerType.GetField("SegmentPool", Static)!.GetValue(null)!;
            var slots = (Array)pool.GetType().GetField("_slots", Instance)!.GetValue(pool)!;
            Require(slots.Length == Capacity, "The retained pool exceeded its bound.");
            var seen = new HashSet<object>();
            for (var index = 0; index < slots.Length; index++)
            {
                var segment = slots.GetValue(index);
                if (segment is not null)
                {
                    Require(seen.Add(segment), "The pool contains a duplicate segment.");
                    RequireReleased(segment);
                }
            }
            return seen.Count;
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
