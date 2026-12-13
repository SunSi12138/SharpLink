namespace SharpLink.Runtime;

internal sealed partial class StreamFlowController
{
    // Pending links and membership are changed only under _gate. Once detached,
    // a batch owns Next; cancellation checks only the pending queue, not that link.
    private struct CreditWaiterQueue
    {
        private CreditWaiter? _last;
        public CreditWaiter? First { get; private set; }
        public readonly CreditWaiter? Last => _last;
        public int Count { get; private set; }

        public readonly bool Contains(CreditWaiter waiter)
            => waiter.Previous is not null || ReferenceEquals(First, waiter);

        public void AddLast(CreditWaiter waiter)
        {
            Debug.Assert(waiter.Previous is null && waiter.Next is null);
            waiter.Previous = _last;
            if (_last is { } last)
                last.Next = waiter;
            else
                First = waiter;
            _last = waiter;
            Count++;
        }

        public void Remove(CreditWaiter waiter)
        {
            Debug.Assert(Contains(waiter));
            var next = waiter.Next;
            var previous = waiter.Previous;
            if (previous is not null)
                previous.Next = next;
            else
                First = next;
            if (next is not null)
                next.Previous = previous;
            else
                _last = previous;
            waiter.Previous = null;
            waiter.Next = null;
            Count--;
        }
    }

    // Admission order is frozen under _gate; signal all detached waiters outside it.
    private struct CreditCompletionBatch
    {
        private CreditWaiter? _first;
        private CreditWaiter? _last;
        public readonly bool IsEmpty => _first is null;

        public void Add(CreditWaiter waiter)
        {
            Debug.Assert(waiter.Previous is null && waiter.Next is null);
            if (_last is { } last)
                last.Next = waiter;
            else
                _first = waiter;
            _last = waiter;
        }

        public readonly void Complete(Exception? failure = null)
        {
            var waiter = _first;
            while (waiter is not null)
            {
                var next = waiter.Next;
                waiter.Next = null;
                waiter.Complete(failure ?? waiter.Rejection);
                waiter = next;
            }
        }
    }
}
