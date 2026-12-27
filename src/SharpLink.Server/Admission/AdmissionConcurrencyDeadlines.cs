namespace SharpLink.Server;

internal sealed partial class ResizableConcurrencyState
{
    private ReservedDeadlines? _reservedDeadlines;

    internal interface IReservedWaiter : IWaiter
    {
        RpcDeadline NativeDeadline { get; }
    }

    internal void WakeReservedDeadlineTimerForTests() => ExpireReservedWaiters();

    // A wake owns no node references. A queued callback from an older arm
    // must check the current FIFO and each request's original monotonic clock.
    // Removing due nodes under the grant lock gives cancellation and a racing
    // resize exactly one owner. Registration teardown and publication can
    // reenter the controller, so both run outside the lock.
    private void ExpireReservedWaiters()
    {
        IWaiter? canceled = null;
        IWaiter? tail = null;
        lock (_gate)
        {
            if (_disposed != 0 || _reservedDeadlines is not { } deadlines)
                return;

            var draining = OwnerKernel.IsDraining;
            var now = TimeProvider.System.GetTimestamp();
            RpcDeadline next = default;
            for (var waiter = _waiterHead; waiter is not null;)
            {
                var following = waiter.State.Next;
                if (waiter is IReservedWaiter reserved && reserved.NativeDeadline is { HasValue: true } deadline)
                {
                    if (draining || deadline.IsExpired(now))
                    {
                        RemoveWaiterLocked(waiter);
                        if (tail is null)
                            canceled = waiter;
                        else
                            tail.State.Next = waiter;
                        tail = waiter;
                    }
                    else if (!next.HasValue || deadline.IsEarlierOrEqual(next, now))
                        next = deadline;
                }
                waiter = following;
            }

            deadlines.RearmLocked(next);
        }

        while (canceled is not null)
        {
            var next = canceled.State.Next;
            canceled.State.Next = null;
            if (canceled.State.TryRetireRegistration(out _))
                canceled.PublishCanceled(default);
            canceled = next;
        }
    }

    internal static void ArmReservedDeadlineTimer(ITimer timer, RpcDeadline deadline, TimeProvider clock)
    {
        // Change samples a relative delay. A pause before that sample can
        // consume most of a survivor's budget without crossing its deadline.
        var milliseconds = RoundedDelay(deadline.GetRemaining(clock));
        for (var attempt = 0; attempt < 2; attempt++)
        {
            timer.Change(TimeSpan.FromMilliseconds(milliseconds), Timeout.InfiniteTimeSpan);
            if (milliseconds == 0)
                return;
            var remaining = RoundedDelay(deadline.GetRemaining(clock));
            if (remaining >= milliseconds)
                return;
            milliseconds = remaining;
        }

        // A second pause must not keep the grant lock busy retrying. The
        // wake checks absolute expiry before detaching any waiter.
        timer.Change(TimeSpan.Zero, Timeout.InfiniteTimeSpan);

        static long RoundedDelay(TimeSpan remaining)
        {
            var ticks = Math.Min(remaining.Ticks, SharpLinkTimer.MaximumDelay.Ticks);
            return (ticks + TimeSpan.TicksPerMillisecond - 1) / TimeSpan.TicksPerMillisecond;
        }
    }

    // The kernel already bounds the FIFO. Only scan on a timer wake or drain,
    // leaving a harmless earlier wake when the first request completes. No
    // second ordering structure or per-request timer is needed on a grant.
    private sealed class ReservedDeadlines : IDisposable
    {
        private readonly ITimer _timer;
        private readonly CancellationTokenRegistration _drain;
        private RpcDeadline _armed;

        internal ReservedDeadlines(ResizableConcurrencyState owner)
        {
            if (ExecutionContext.IsFlowSuppressed())
                _timer = CreateTimer(owner);
            else
            {
                using var flow = ExecutionContext.SuppressFlow();
                _timer = CreateTimer(owner);
            }
            try
            {
                _drain = owner.OwnerKernel.DrainingToken.UnsafeRegister(
                    static state => ((ResizableConcurrencyState)state!).ExpireReservedWaiters(), owner);
            }
            catch
            {
                _timer.Dispose();
                throw;
            }
        }

        private static ITimer CreateTimer(ResizableConcurrencyState owner)
            => TimeProvider.System.CreateTimer(
                static state => ((ResizableConcurrencyState)state!).ExpireReservedWaiters(),
                owner, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

        internal void RegisterLocked(RpcDeadline deadline)
        {
            if (!_armed.HasValue || !_armed.IsEarlierOrEqual(deadline, TimeProvider.System.GetTimestamp()))
                RearmLocked(deadline);
        }

        internal void RearmLocked(RpcDeadline next)
        {
            if (next.HasValue)
                ArmReservedDeadlineTimer(_timer, next, TimeProvider.System);
            _armed = next;
        }

        public void Dispose()
        {
            _drain.Dispose();
            _timer.Dispose();
        }
    }
}
