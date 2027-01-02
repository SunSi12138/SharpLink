namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    // Arm the outer deadline or the first proposal exchange on the initiating
    // stack only. The remote approval and both session pumps keep real clocks.
    private sealed class OfferTimerClock(string fault) : TimeProvider
    {
        private int _thread, _remaining, _disposed;
        private Action? _expire;

        internal Task<RpcPromotionResult> Start(PeerSession session, RpcRollout rollout, CancellationToken token)
        {
            _remaining = fault == "exchange" ? 2 : 1;
            _thread = Environment.CurrentManagedThreadId;
            try { return session.PromoteTogetherAsync(rollout, token).AsTask(); }
            finally { _thread = 0; }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (Environment.CurrentManagedThreadId != _thread || --_remaining != 0)
                return base.CreateTimer(callback, state, dueTime, period);
            var timer = base.CreateTimer(callback, state, dueTime, period);
            if (fault == "expire") _expire = () => callback(state);
            return new OfferTimer(timer, () =>
            {
                Interlocked.Increment(ref _disposed);
                if (fault != "expire") throw new InvalidOperationException("A control timer failed during cleanup.");
            });
        }

        internal void Expire() => (Interlocked.Exchange(ref _expire, null)
            ?? throw new InvalidOperationException("No promotion deadline was armed."))();

        internal void Verify() => Check(Volatile.Read(ref _disposed) == 1, "The selected promotion timer was not disposed once.");

        private sealed class OfferTimer(ITimer timer, Action onDispose) : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => timer.Change(dueTime, period);
            public ValueTask DisposeAsync() { Dispose(); return default; }
            public void Dispose()
            {
                timer.Dispose();
                onDispose();
            }
        }
    }

    [Test, MatrixDataSource]
    public Task PromotionDeadlineDistinguishesExpiryBeforeAndAfterPublication(
        [Matrix(false, true)] bool reverse, [Matrix("approval", "published")] string phase)
        => CheckPromotionBarrier(reverse, true, phase, "timeout", new OfferTimerClock("expire"));

    [Test, MatrixDataSource]
    public Task AThrowingTimerCannotHideAnApprovedOrCommittedPromotion(
        [Matrix(false, true)] bool reverse, [Matrix("published", "draining")] string phase,
        [Matrix("promotion", "exchange")] string timer)
        => CheckPromotionBarrier(reverse, false, phase, "cancel", new OfferTimerClock(timer));
}
