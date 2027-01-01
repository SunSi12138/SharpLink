namespace SharpLink;

public sealed partial class PeerSession
{
    private readonly ReceiveWindow _receiveWindow;

    /// <summary>Gets the incoming stream capacity reserved in maximum-payload units, including any partial last unit.</summary>
    public int ReservedStreamBytes => _receiveWindow.ReservedBytes;

    // A grant charges the entire possible Item body before sending Credit.
    // The first pull and every pull in a single-window session grant one item,
    // even when several independent pulls can fit in that same window.
    private sealed class ReceiveWindow(int capacity, int maximum)
    {
        private readonly Lock _gate = new();
        private readonly LinkedList<Waiter> _pending = new();
        private int _used, _outputs, _batched;

        internal sealed class Waiter(PeerCall.Incoming stream) : TaskCompletionSource<int>(
            TaskCreationOptions.RunContinuationsAsynchronously)
        {
            internal readonly PeerCall.Incoming Stream = stream;
        }

        internal int ReservedBytes
        {
            get
            {
                // Preserve the public whole-slot estimate while
                // accounting for the exact reservations inside each slot.
                long bytes = Volatile.Read(ref _used);
                return (int)Math.Min(capacity, (bytes + maximum - 1) / maximum * maximum);
            }
        }

        // PeerCall may enter this lock, never the reverse. A queued grant,
        // rejection or withdrawal completes its private waiter asynchronously.
        internal bool TryAcquireFirst(PeerCall.Incoming output)
        {
            lock (_gate) return _pending.Count == 0 && TryReserve(output, false) == 1;
        }

        internal ValueTask<int> Acquire(PeerCall.Incoming stream, bool allowBatch)
        {
            lock (_gate)
            {
                if (_pending.Count == 0 || RelatedBytes(stream) != 0)
                {
                    int count = TryReserve(stream, allowBatch && _pending.Count == 0);
                    if (count != 0) return new(count);
                }
                var waiter = new Waiter(stream);
                stream.Pending = _pending.AddLast(waiter);
                return new(waiter.Task);
            }
        }

        // A sibling input or opposite direction can be waiting for us before
        // it can produce even one item. If the two grants cannot coexist,
        // return a definite capacity error. Unrelated calls still wait in FIFO.
        private int RelatedBytes(PeerCall.Incoming stream) =>
            stream.Owner.ReceiveBytes + (stream.Output ? _used - _outputs : _outputs);

        private int TryReserve(PeerCall.Incoming stream, bool allowBatch)
        {
            int width = stream.Width == 0 ? maximum : stream.Width;
            int available = capacity - _used;
            if (available < width)
                return capacity - RelatedBytes(stream) < width ? -1 : 0;
            int count = 1;
            if (allowBatch && capacity / maximum >= 2)
            {
                count = Math.Clamp(Math.Min(available, maximum - _batched) / width, 1, PeerFrame.MaxStreamCredit);
                if (count > 1) _batched += count * width;
            }
            stream.Batch = count > 1;
            stream.Charged = count * width;
            stream.Owner.ReceiveBytes += stream.Charged;
            if (stream.Output) _outputs += stream.Charged;
            _used += stream.Charged;
            return count;
        }

        internal void Withdraw(PeerCall.Incoming stream)
        {
            lock (_gate)
            {
                if (stream.Pending is not { } waiter) return;
                Remove(waiter, 0);
                Wake();
            }
        }

        internal void Release(PeerCall.Incoming stream)
        {
            lock (_gate)
            {
                if (stream.Pending is { } waiter) Remove(waiter, 0);
                else if (stream.Charged != 0)
                {
                    _used -= stream.Charged;
                    if (stream.Output) _outputs -= stream.Charged;
                    stream.Owner.ReceiveBytes -= stream.Charged;
                    if (stream.Batch) _batched -= stream.Charged;
                    stream.Charged = 0;
                }
                else return;
                Wake();
            }
        }

        private void Wake()
        {
            // Earlier waiters may themselves acquire a sibling's only slot.
            // Recheck dependencies even for readers already in the queue.
            for (var node = _pending.First; node != null;)
            {
                var next = node.Next;
                var stream = node.Value.Stream;
                if (node == _pending.First || RelatedBytes(stream) != 0)
                {
                    int count = TryReserve(stream, false);
                    if (count != 0) Remove(node, count);
                }
                node = next;
            }
        }

        private void Remove(LinkedListNode<Waiter> node, int count)
        {
            _pending.Remove(node);
            node.Value.Stream.Pending = null;
            node.Value.SetResult(count);
        }
    }
}
