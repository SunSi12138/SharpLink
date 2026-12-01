namespace SharpLink.Runtime;

internal sealed partial class PooledAsyncStreamDispatcher<T>
{
    // These helpers run only after the existing return CAS and final owner checks.
    // Until physical-owner disposal succeeds, the prepared chain is stack-local.
    private static BufferSegment? PrepareSharedSegmentReturns(
        BufferSegment? active, BufferSegment? free)
    {
        BufferSegment? prepared = null;
        while (active is { } activeSegment)
        {
            active = activeSegment.Next;
            prepared = PrepareSharedSegment(activeSegment, prepared);
        }
        while (free is { } freeSegment)
        {
            free = freeSegment.FreeNext;
            prepared = PrepareSharedSegment(freeSegment, prepared);
        }
        return prepared;
    }

    private static BufferSegment PrepareSharedSegment(BufferSegment segment, BufferSegment? head)
    {
        if (RuntimeHelpers.IsReferenceOrContainsReferences<T>())
            Array.Clear(segment.Items);
        Array.Clear(segment.EncodedByteCounts);
        segment.Published = 0;
        segment.Next = null;
        segment.FreeNext = head;
        return segment;
    }

    private static void UnlinkSharedSegmentReturns(BufferSegment? head)
    {
        while (head is { } segment)
        {
            head = segment.FreeNext;
            segment.FreeNext = null;
        }
    }

    internal static StreamSegmentCacheSnapshot GetSharedSegmentCacheSnapshotForTests()
        => SharedSegmentCache.Snapshot();

    // A test must quiesce its own closed T before switching its isolated budget.
    // Production always uses StreamSegmentCacheBudget.Shared.
    internal static void UseSharedSegmentCacheBudgetForTests(StreamSegmentCacheBudget budget)
    {
        ArgumentNullException.ThrowIfNull(budget);
        SharedSegmentCache.UseBudgetForTests(budget);
    }

    private static class SharedSegmentCache
    {
        private const int MaxRetainedPerType = 64;
        private static readonly BufferSegment?[] s_heads = new BufferSegment?[5];
        private static readonly bool s_canRetain = !typeof(T).IsCollectible;
        private static StreamSegmentCacheBudget s_budget = StreamSegmentCacheBudget.Shared;
        private static int s_count;
        private static long s_payloadBytes;

        internal static BufferSegment Rent(int capacity)
        {
            var bucket = Bucket(capacity);
            if (s_canRetain && bucket >= 0)
            {
                lock (s_budget.Gate)
                {
                    if (s_heads[bucket] is { } segment)
                    {
                        s_heads[bucket] = segment.FreeNext;
                        segment.FreeNext = null;
                        var bytes = PayloadBytes(capacity);
                        s_count--;
                        s_payloadBytes -= bytes;
                        s_budget.Release(bytes);
                        return segment;
                    }
                }
            }
            // Exact logical capacity is preserved on both cache hits and misses.
            return new BufferSegment(capacity);
        }

        internal static void ReturnPreparedChain(BufferSegment? head)
        {
            while (head is { } segment)
            {
                // Read the next local owner before publishing this segment. A renter
                // may immediately overwrite its links and arrays after publication.
                head = segment.FreeNext;
                segment.FreeNext = null;
                Return(segment);
            }
        }

        private static void Return(BufferSegment segment)
        {
            var bucket = Bucket(segment.Items.Length);
            if (!s_canRetain || bucket < 0)
                return;
            var bytes = PayloadBytes(segment.Items.Length);
            lock (s_budget.Gate)
            {
                if (s_count == MaxRetainedPerType || !s_budget.TryReserve(bytes))
                    return;
                segment.FreeNext = s_heads[bucket];
                s_heads[bucket] = segment;
                s_count++;
                s_payloadBytes += bytes;
            }
        }

        internal static void Clear()
        {
            lock (s_budget.Gate)
            {
                for (var bucket = 0; bucket < s_heads.Length; bucket++)
                {
                    var segment = s_heads[bucket];
                    s_heads[bucket] = null;
                    while (segment is not null)
                    {
                        var next = segment.FreeNext;
                        segment.FreeNext = null;
                        s_budget.Release(PayloadBytes(segment.Items.Length));
                        segment = next;
                    }
                }
                s_count = 0;
                s_payloadBytes = 0;
            }
        }

        internal static StreamSegmentCacheSnapshot Snapshot()
        {
            lock (s_budget.Gate)
                return new(s_count, s_payloadBytes,
                    s_budget.RetainedCount, s_budget.RetainedPayloadBytes,
                    MaxRetainedPerType, StreamSegmentCacheBudget.MaxRetainedSegments,
                    StreamSegmentCacheBudget.MaxRetainedPayloadBytes);
        }

        internal static void UseBudgetForTests(StreamSegmentCacheBudget budget)
        {
            Clear();
            s_budget = budget;
        }

        private static long PayloadBytes(int capacity)
            => ((long)Unsafe.SizeOf<T>() + sizeof(int)) * capacity;

        private static int Bucket(int capacity) => capacity switch
        {
            16 => 0,
            32 => 1,
            64 => 2,
            128 => 3,
            256 => 4,
            _ => -1,
        };
    }
}
