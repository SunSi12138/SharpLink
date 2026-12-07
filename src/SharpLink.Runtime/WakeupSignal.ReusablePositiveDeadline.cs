using System;
using System.Threading;

namespace SharpLink.Runtime;

internal sealed partial class WakeupSignal
{
    private const long MaximumReusableTimerTicks = 16 * TimeSpan.TicksPerMillisecond;
    private ReusablePositiveDeadline? _reusablePositiveDeadline;

    internal ValueTask<bool> WaitForBatchAsync(
        TimeProvider timeProvider, TimeSpan delay, TimeSpan maxLatency, out bool reusable)
    {
        reusable = ReferenceEquals(timeProvider, TimeProvider.System) &&
            delay.Ticks >= TimeSpan.TicksPerMillisecond && maxLatency.Ticks <= MaximumReusableTimerTicks;
        return reusable
            ? WaitForReusablePositiveAsync(timeProvider, delay)
            : WaitForPumpAsync(timeProvider, delay);
    }

    internal ValueTask<bool> WaitForReusablePositiveAsync(TimeProvider timeProvider, TimeSpan delay)
    {
        var wait = _pump.Reset();
        var arm = (++_generation << GenerationShift) | DeadlineBit | PumpSourceBit;
        var prev = Interlocked.Exchange(ref _state, arm);
        if (prev == Latched && Interlocked.CompareExchange(ref _state, Idle, arm) == arm)
            CompleteSignal(arm);

        if (Volatile.Read(ref _state) == arm)
            (_reusablePositiveDeadline ??= new(this, timeProvider)).Start(arm, delay);

        return wait;
    }

    // Only the pump disarms a producer-won timer, after consuming that wake and
    // before entering another batch wait. Producers still only claim the wake token.
    internal void DisarmReusablePositiveWait() => _reusablePositiveDeadline?.Disarm();

    internal void DisposeReusablePositiveWait()
    {
        var deadline = _reusablePositiveDeadline;
        _reusablePositiveDeadline = null;
        deadline?.Dispose();
    }

    private sealed class ReusablePositiveDeadline : IDisposable
    {
        private readonly Lock _gate = new();
        private readonly WakeupSignal _owner;
        private readonly TimeProvider _clock;
        private readonly long _frequency;
        private readonly ITimer _timer;
        private long _arm;
        private long _notBefore;

        internal ReusablePositiveDeadline(WakeupSignal owner, TimeProvider timeProvider)
        {
            _owner = owner;
            _clock = timeProvider;
            _frequency = timeProvider.TimestampFrequency;
            if (ExecutionContext.IsFlowSuppressed())
            {
                _timer = CreateTimer();
            }
            else
            {
                using var flow = ExecutionContext.SuppressFlow();
                _timer = CreateTimer();
            }
        }

        internal void Start(long arm, TimeSpan delay)
        {
            lock (_gate)
            {
                if (Volatile.Read(ref _owner._state) != arm)
                    return;
                // System timers truncate the requested delay to whole milliseconds.
                var effectiveDelay = TimeSpan.FromMilliseconds(delay.Ticks / TimeSpan.TicksPerMillisecond);
                _notBefore = SharpLinkTime.AddDuration(_clock.GetTimestamp(), effectiveDelay, _frequency);
                _arm = arm;
                _timer.Change(delay, Timeout.InfiniteTimeSpan);
            }
        }

        internal void Disarm()
        {
            lock (_gate)
            {
                if (_arm == Idle)
                    return;
                _arm = Idle;
                _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                _arm = Idle;
                _timer.Dispose();
            }
        }

        private ITimer CreateTimer() => _clock.CreateTimer(
            static state => ((ReusablePositiveDeadline)state!).Fire(),
            this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

        private void Fire()
        {
            long arm;
            lock (_gate)
            {
                arm = _arm;
                if (arm == Idle || Volatile.Read(ref _owner._state) != arm)
                    return;

                // Change can leave a previously dispatched callback outstanding.
                // Only the current arm's own effective due point can expire it.
                var remaining = unchecked(_notBefore - _clock.GetTimestamp());
                if (remaining > 0)
                {
                    var milliseconds = Math.Ceiling(remaining * 1_000d / _frequency);
                    _timer.Change(TimeSpan.FromMilliseconds(milliseconds), Timeout.InfiniteTimeSpan);
                    return;
                }

                _arm = Idle;
            }

            if (Interlocked.CompareExchange(ref _owner._state, Idle, arm) == arm)
                _owner._pump.Complete(signalled: false);
        }
    }
}
