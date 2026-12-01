namespace SharpLink.Runtime;

internal sealed partial class PooledAsyncStreamDispatcher<T>
{
    // Only the exclusive oversized return path (never item delivery) scrubs and publishes.
    private static BufferSegment? PrepareSegmentReturns(BufferSegment active, BufferSegment? free, out BufferSegment? initial)
    {
        BufferSegment? prepared = null;
        initial = null;
        var count = 0;
        for (BufferSegment? segment = active; segment is not null &&
             (count < StreamSegmentPoolScope.MaxRetainedSegments || initial is null);)
        {
            var next = segment.Next;
            PrepareDetachedSegment(segment, ref prepared, ref count, ref initial);
            segment = next;
        }
        for (var segment = free; segment is not null &&
             (count < StreamSegmentPoolScope.MaxRetainedSegments || initial is null);)
        {
            var next = segment.FreeNext;
            PrepareDetachedSegment(segment, ref prepared, ref count, ref initial);
            segment = next;
        }
        return prepared;
    }

    private static void PrepareDetachedSegment(
        BufferSegment segment, ref BufferSegment? prepared, ref int count, ref BufferSegment? initial)
    {
        if (initial is null && segment.Items.Length == InitialCapacity)
            initial = PrepareSegment(segment, head: null);
        else if (count < StreamSegmentPoolScope.MaxRetainedSegments)
        {
            prepared = PrepareSegment(segment, prepared);
            count++;
        }
    }

    private static BufferSegment PrepareSegment(BufferSegment segment, BufferSegment? head)
    {
        if (RuntimeHelpers.IsReferenceOrContainsReferences<T>())
            Array.Clear(segment.Items);
        Array.Clear(segment.EncodedByteCounts);
        segment.Published = 0;
        segment.Next = null;
        segment.FreeNext = head;
        return segment;
    }
}
