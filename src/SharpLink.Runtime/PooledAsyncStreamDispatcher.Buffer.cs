namespace SharpLink.Runtime;

internal sealed partial class PooledAsyncStreamDispatcher<T>
{
    // --------------------------
    // SPSC segmented buffer primitives
    // --------------------------

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Enqueue(T item, int encodedByteCount)
    {
        var segment = _producerSegment;
        var index = _producerIndex;
        if (index == segment.Items.Length)
        {
            BufferSegment next;
            if (TakeFreeSegment() is { } recycled)
            {
                next = recycled;
            }
            else
            {
                var retainedCapacityRemaining = ShrinkThreshold - _totalCapacity;
                var nextCapacity = retainedCapacityRemaining > 0
                    ? Math.Min(segment.Items.Length << 1, retainedCapacityRemaining)
                    : Math.Min(segment.Items.Length << 1, ShrinkThreshold);
                next = new BufferSegment(nextCapacity);
                _totalCapacity += nextCapacity;
            }
            Volatile.Write(ref segment.Next, next);
            _producerSegment = segment = next;
            _producerIndex = index = 0;
        }

        segment.Items[index] = item;
        segment.EncodedByteCounts[index] = encodedByteCount;
        _producerIndex = index + 1;
        Volatile.Write(ref segment.Published, index + 1);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryDequeue(out T value, out int encodedByteCount)
    {
        if (!TryAcquireLocalAbortDelivery())
        {
            // A pending move woken by disposal must see its original EOF or error.
            // Disposal is now the only reader allowed to touch the remaining buffer.
            if (Volatile.Read(ref _consumerTerminal) != ConsumerTerminalLocalAbort)
            {
                value = default!;
                encodedByteCount = 0;
                return false;
            }
            var error = _error ?? new OperationCanceledException(
                "The response stream was terminated before buffered delivery.");
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
        }

        var releaseDelivery = true;
        try
        {
            if (!TryDequeueCore(out value, out encodedByteCount))
                return false;

            // A successful dequeue transfers this claim to PublishDequeuedItem. Keeping the
            // claim active across the method boundary is what makes dequeue -> Current -> credit
            // one indivisible user-visible publication against a local terminal.
            releaseDelivery = false;
            return true;
        }
        finally
        {
            if (releaseDelivery)
                ReleaseLocalAbortDelivery();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void PublishDequeuedItem(T value, int encodedByteCount)
    {
        try
        {
            SetCurrent(value);
            NotifyBytesConsumed(encodedByteCount);
        }
        finally
        {
            ReleaseLocalAbortDelivery();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryDequeueCore(out T value, out int encodedByteCount)
    {
        while (true)
        {
            var segment = _consumerSegment;
            var index = _consumerIndex;
            var published = Volatile.Read(ref segment.Published);
            if (index < published)
            {
                value = segment.Items[index];
                encodedByteCount = segment.EncodedByteCounts[index];
                if (RuntimeHelpers.IsReferenceOrContainsReferences<T>())
                    segment.Items[index] = default!;
                segment.EncodedByteCounts[index] = 0;
                _consumerIndex = index + 1;
                Volatile.Write(ref _consumedItems, unchecked(_consumedItems + 1));
                return true;
            }

            if (index == segment.Items.Length && Volatile.Read(ref segment.Next) is { } next)
            {
                _consumerSegment = next;
                _consumerIndex = 0;
                Volatile.Write(ref segment.Next, null);
                Volatile.Write(ref segment.Published, 0);
                ReturnFreeSegment(segment);
                continue;
            }

            value = default!;
            encodedByteCount = 0;
            return false;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool IsEmpty()
        => Volatile.Read(ref _reservedItems) == Volatile.Read(ref _consumedItems);

    private BufferSegment? TakeFreeSegment()
    {
        // No pop-ABA: the SPSC producer is the sole remover while the lease is
        // active; all other active callers only publish previously owned nodes.
        var head = Volatile.Read(ref _freeSegments);
        while (head is not null)
        {
            var observed = Interlocked.CompareExchange(ref _freeSegments, head.FreeNext, head);
            if (ReferenceEquals(observed, head))
            {
                head.FreeNext = null;
                return head;
            }
            head = observed;
        }
        return null;
    }

    private void ReturnFreeSegment(BufferSegment segment)
    {
        // The returned node belongs to this caller until its publication. Never
        // dereference the observed head's link: only the remover owns that link.
        var head = Volatile.Read(ref _freeSegments);
        while (true)
        {
            segment.FreeNext = head;
            var observed = Interlocked.CompareExchange(ref _freeSegments, segment, head);
            if (ReferenceEquals(observed, head))
                return;
            head = observed;
        }
    }

    private sealed class BufferSegment(int capacity)
    {
        internal readonly T[] Items = new T[capacity];
        internal readonly int[] EncodedByteCounts = new int[capacity];
        internal int Published;
        internal BufferSegment? Next;
        // Separate from the active data chain; cleared before producer ownership resumes.
        internal BufferSegment? FreeNext;
    }
}
