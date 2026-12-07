using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace SharpLink.Runtime;

internal sealed partial class WakeupSignal
{
    private const long MaximumReusableTimerTicks = 16 * TimeSpan.TicksPerMillisecond;
    private ReusablePositiveDeadline? _reusablePositiveDeadline;

    internal ValueTask<bool> WaitForBatchAsync(
        TimeProvider timeProvider, TimeSpan delay, TimeSpan maxLatency, long batchDeadlineTimestamp, out bool reusable)
    {
        reusable = OperatingSystem.IsWindows() && ReferenceEquals(timeProvider, TimeProvider.System) &&
            delay.Ticks >= TimeSpan.TicksPerMillisecond && maxLatency.Ticks <= MaximumReusableTimerTicks;
        return reusable
            ? WaitForReusablePositiveAsync(timeProvider, delay, batchDeadlineTimestamp)
            : WaitForPumpAsync(timeProvider, delay);
    }

    internal ValueTask<bool> WaitForReusablePositiveAsync(
        TimeProvider timeProvider, TimeSpan delay, long batchDeadlineTimestamp, Func<long>? readMillisecondsForTests = null)
    {
        var wait = _pump.Reset();
        var arm = (++_generation << GenerationShift) | DeadlineBit | PumpSourceBit;
        var prev = Interlocked.Exchange(ref _state, arm);
        if (prev == Latched && Interlocked.CompareExchange(ref _state, Idle, arm) == arm)
            CompleteSignal(arm);

        if (Volatile.Read(ref _state) == arm)
            (_reusablePositiveDeadline ??= new(this, timeProvider, readMillisecondsForTests))
                .Start(arm, delay, batchDeadlineTimestamp);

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

    // TimerQueue on Windows uses unbiased interrupt time in whole milliseconds.
    // Environment.TickCount64 uses a different clock on .NET 10 Windows.
    private static long ReadWindowsTimerMilliseconds()
    {
        int succeeded = QueryUnbiasedInterruptTime(out ulong time100ns);
        Debug.Assert(succeeded != 0);
        return (long)(time100ns / TimeSpan.TicksPerMillisecond);
    }

    [LibraryImport("kernel32.dll")]
    private static partial int QueryUnbiasedInterruptTime(out ulong time100ns);

    private sealed class ReusablePositiveDeadline : IDisposable
    {
        private readonly Lock _gate = new();
        private readonly WakeupSignal _owner;
        private readonly TimeProvider _clock;
        private readonly Func<long>? _readMillisecondsForTests;
        private readonly ITimer _timer;
        private long _arm;
        private long _notBefore;
        private long _batchDeadlineTimestamp;

        internal ReusablePositiveDeadline(
            WakeupSignal owner, TimeProvider timeProvider, Func<long>? readMillisecondsForTests)
        {
            _owner = owner;
            _clock = timeProvider;
            _readMillisecondsForTests = readMillisecondsForTests;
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

        internal void Start(long arm, TimeSpan delay, long batchDeadlineTimestamp)
        {
            lock (_gate)
            {
                if (Volatile.Read(ref _owner._state) != arm)
                    return;
                _arm = arm;
                _batchDeadlineTimestamp = batchDeadlineTimestamp;
                _timer.Change(delay, Timeout.InfiniteTimeSpan);
                // Sample after Change: an old callback must not use a time before
                // TimerQueue could have installed this arm. Keep its truncation.
                _notBefore = ReadTimerMilliseconds() + delay.Ticks / TimeSpan.TicksPerMillisecond;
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

        private long ReadTimerMilliseconds() => _readMillisecondsForTests?.Invoke() ?? ReadWindowsTimerMilliseconds();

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

                // A callback from an older arm can still arrive. The native
                // fence protects this arm, but a late post-Change sample must
                // never give the batch another window beyond its original deadline.
                var nativeRemaining = unchecked(_notBefore - ReadTimerMilliseconds());
                if (nativeRemaining > 0)
                {
                    var budget = SharpLinkTime.GetRemaining(
                        _batchDeadlineTimestamp, _clock.GetTimestamp(), _clock.TimestampFrequency);
                    if (budget > TimeSpan.Zero)
                    {
                        var nativeDelay = TimeSpan.FromMilliseconds(nativeRemaining);
                        _timer.Change(nativeDelay < budget ? nativeDelay : budget, Timeout.InfiniteTimeSpan);
                        // Change itself can cross the original deadline.
                        if (_clock.GetTimestamp() < _batchDeadlineTimestamp)
                            return;
                    }

                    // A stale delivery may have left this one-shot scheduled.
                    _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                }

                _arm = Idle;
            }

            if (Interlocked.CompareExchange(ref _owner._state, Idle, arm) == arm)
                _owner._pump.Complete(signalled: false);
        }
    }
}
