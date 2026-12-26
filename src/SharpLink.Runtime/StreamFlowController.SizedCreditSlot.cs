namespace SharpLink.Runtime;

internal sealed partial class StreamFlowController
{
    // The cap only controls cached implementation objects; overflow uses the same wire FIFO.
    private const int MaxSizedCreditSlots = 32;
    private SizedCreditWaiter? _idleSizedCreditSlots;
    private int _chargedSizedCreditSlots;

    private SizedCreditWaiter? TryRentSizedCreditSlot(SendState state, StreamKey key, int encodedBytes)
    {
        Debug.Assert(_gate.IsHeldByCurrentThread);
        var previous = state.SizedCreditSlot;
        if (previous is not null && !previous.CanDisplaceAfterConsumption)
            return null;
        var slot = _idleSizedCreditSlots;
        if (slot is null)
        {
            if (_chargedSizedCreditSlots >= Math.Min(MaxSizedCreditSlots, _maxConcurrentStreams))
                return null;
            slot = new SizedCreditWaiter(this);
            _chargedSizedCreditSlots++;
        }
        else
        {
            _idleSizedCreditSlots = (SizedCreditWaiter?)slot.Next;
            slot.Next = null;
        }
        // The prior receipt has been consumed, but its publisher may still be
        // unwinding SetResult. It remains charged and cannot be reset until it exits.
        previous?.Detach(forConsumedHandoff: true);
        slot.Attach(state, key, encodedBytes);
        state.SizedCreditSlot = slot;
        return slot;
    }

    private void ReturnCompletedSizedCreditSlot(SizedCreditWaiter slot)
    {
        lock (_gate)
        {
            bool canCache;
            if (slot.Direction is { } direction && slot.DirectionLease == direction.Lease &&
                ReferenceEquals(direction.SizedCreditSlot, slot))
            {
                direction.SizedCreditSlot = null;
                canCache = true;
            }
            else
            {
                // A stop/retirement detach must not re-enter the pool. A consumed
                // handoff never touches its former direction, only the live session cache.
                Debug.Assert(slot.Direction is null);
                canCache = slot.DetachedForConsumedHandoff && _terminalException is null;
            }

            slot.Detach();
            if (canCache && slot.MayReuse)
            {
                slot.ResetForIdle(); // Erase the old continuation, not just the credit key.
                slot.Next = _idleSizedCreditSlots;
                _idleSizedCreditSlots = slot;
                return;
            }
            _chargedSizedCreditSlots--;
        }
    }

    private void DropSizedCreditSlot(SendState state)
    {
        if (state.SizedCreditSlot is not { } slot)
            return;
        state.SizedCreditSlot = null;
        slot.Detach();
        // A detached, unconsumed receipt must not admit a new slot past the cap.
        // Preserve its charge without keeping a reference back from the controller.
    }

    private void ClearSizedCreditSlots()
    {
        if (_chargedSizedCreditSlots == 0)
            return;
        foreach (var state in _sendStates.Values)
            DropSizedCreditSlot(state);
        while (_idleSizedCreditSlots is { } slot)
        {
            _idleSizedCreditSlots = (SizedCreditWaiter?)slot.Next;
            slot.Next = null;
            _chargedSizedCreditSlots--;
        }
    }

    private sealed class SizedCreditWaiter(StreamFlowController owner) : CreditWaiter(owner), IValueTaskSource, IValueTaskSource<bool>
    {
        private const int Published = 1;
        private const int Consumed = 2;
        private const int Finished = Published | Consumed;
        private ManualResetValueTaskSourceCore<bool> _source = new() { RunContinuationsAsynchronously = true };
        private int _settlement;
        private bool _reuseRejected;
        internal SendState? Direction { get; private set; }
        internal long DirectionLease { get; private set; }
        internal bool MayReuse => !Volatile.Read(ref _reuseRejected);
        internal bool CanDisplaceAfterConsumption => (Volatile.Read(ref _settlement) & Consumed) != 0 && MayReuse;
        internal bool DetachedForConsumedHandoff { get; private set; }

        internal void Attach(SendState state, StreamKey key, int encodedBytes)
        {
            Debug.Assert(Direction is null && Next is null && Previous is null && !DetachedForConsumedHandoff);
            Direction = state;
            DirectionLease = state.Lease;
            _settlement = 0;
            _reuseRejected = false;
            Prepare(key, encodedBytes, canCreateState: false);
        }

        internal void Detach(bool forConsumedHandoff = false)
        {
            Direction = null;
            DetachedForConsumedHandoff = forConsumedHandoff;
        }
        internal void ResetForIdle() => _source.Reset();
        protected override ValueTask Completion => new(this, _source.Version);
        protected override ValueTask<bool> CompletionResult => new(this, _source.Version);
        protected override void RejectReuse() => Volatile.Write(ref _reuseRejected, true);

        public override void Complete(Exception? rejection)
        {
            RetireRegistration();
            if (rejection is null)
                _source.SetResult(true);
            else
            {
                RejectReuse();
                _source.SetException(rejection);
            }
            Finish(Published);
        }

        public override void CompleteCanceled(CancellationToken cancellationToken)
        {
            RejectReuse();
            RetireRegistration();
            if (ReturnFalseOnCancel)
                _source.SetResult(false);
            else
                _source.SetException(new TaskCanceledException(null, null, cancellationToken));
            Finish(Published);
        }

        private void Finish(int bit)
        {
            // The receipt cannot be consumed until WaitAsync has finished installing or
            // retiring its registration. The publisher may still be inside SetResult.
            // Unregister(false) disqualifies an in-flight callback from reuse; do not join it.
            if (Interlocked.Or(ref _settlement, bit) == (Finished ^ bit))
                Owner.ReturnCompletedSizedCreditSlot(this);
        }

        ValueTaskSourceStatus IValueTaskSource.GetStatus(short token) => _source.GetStatus(token);
        void IValueTaskSource.OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
            => _source.OnCompleted(continuation, state, token, flags);

        void IValueTaskSource.GetResult(short token)
        {
            try { _source.GetResult(token); }
            catch
            {
                // A stale token or a premature read is not consumption of this lease.
                if (_source.Version == token && _source.GetStatus(token) != ValueTaskSourceStatus.Pending)
                    Finish(Consumed);
                throw;
            }
            Finish(Consumed);
        }

        ValueTaskSourceStatus IValueTaskSource<bool>.GetStatus(short token) => _source.GetStatus(token);
        void IValueTaskSource<bool>.OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
            => _source.OnCompleted(continuation, state, token, flags);

        bool IValueTaskSource<bool>.GetResult(short token)
        {
            bool granted;
            try { granted = _source.GetResult(token); }
            catch
            {
                if (_source.Version == token && _source.GetStatus(token) != ValueTaskSourceStatus.Pending)
                    Finish(Consumed);
                throw;
            }
            Finish(Consumed);
            return granted;
        }
    }
}
