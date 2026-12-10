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
        TimeProvider timeProvider, TimeSpan delay, TimeSpan maxLatency, out bool reusable)
    {
        reusable = delay.Ticks >= TimeSpan.TicksPerMillisecond && maxLatency.Ticks <= MaximumReusableTimerTicks &&
            ReferenceEquals(timeProvider, TimeProvider.System) && PositiveTimerPlatform.Supported;
        return reusable
            ? WaitForReusablePositiveAsync(timeProvider, delay)
            : WaitForPumpAsync(timeProvider, delay);
    }

    internal ValueTask<bool> WaitForReusablePositiveAsync(
        TimeProvider timeProvider, TimeSpan delay, Func<long>? readMillisecondsForTests = null)
    {
        var wait = _pump.Reset();
        var arm = (++_generation << GenerationShift) | DeadlineBit | PumpSourceBit;
        var prev = Interlocked.Exchange(ref _state, arm);
        if (prev == Latched && Interlocked.CompareExchange(ref _state, Idle, arm) == arm)
            CompleteSignal(arm);

        if (Volatile.Read(ref _state) == arm)
            (_reusablePositiveDeadline ??= new(this, timeProvider, readMillisecondsForTests))
                .Start(arm, delay);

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

    private static class PositiveTimerPlatform
    {
        // Ignoring early callbacks depends on the timer queue sampling this
        // exact clock. Future runtime versions keep their ordinary timer path.
        internal static readonly bool Supported =
            OperatingSystem.IsWindowsVersionAtLeast(6, 2) && Environment.Version.Major == 10;
    }

    private sealed class ReusablePositiveDeadline : IDisposable
    {
        private readonly Lock _gate = new();
        private readonly WakeupSignal _owner;
        private readonly Func<long>? _readMillisecondsForTests;
        private readonly ITimer _timer;
        private long _arm;
        private long _earliestDueMilliseconds;

        internal ReusablePositiveDeadline(
            WakeupSignal owner, TimeProvider timeProvider, Func<long>? readMillisecondsForTests)
        {
            _owner = owner;
            _readMillisecondsForTests = readMillisecondsForTests;
            if (ExecutionContext.IsFlowSuppressed())
            {
                _timer = CreateTimer(timeProvider);
            }
            else
            {
                using var flow = ExecutionContext.SuppressFlow();
                _timer = CreateTimer(timeProvider);
            }
        }

        internal void Start(long arm, TimeSpan delay)
        {
            lock (_gate)
            {
                if (Volatile.Read(ref _owner._state) != arm)
                    return;
                var dueMilliseconds = delay.Ticks / TimeSpan.TicksPerMillisecond;
                // TimerQueue samples the clock later, inside Change. This is
                // a lower bound, not a way to identify the callback's generation.
                _earliestDueMilliseconds = ReadTimerMilliseconds() + dueMilliseconds;
                _arm = arm;
                _timer.Change(TimeSpan.FromMilliseconds(dueMilliseconds), Timeout.InfiniteTimeSpan);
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

        private ITimer CreateTimer(TimeProvider timeProvider) => timeProvider.CreateTimer(
            static state => ((ReusablePositiveDeadline)state!).Fire(),
            this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

        private void Fire()
        {
            lock (_gate)
            {
                var arm = _arm;
                if (arm == Idle || Volatile.Read(ref _owner._state) != arm)
                    return;

                // Reject delivery before the current lower bound without rearming.
                // An older callback at or after it may request this batch's flush.
                // This only wakes the pump; completion and leases belong to flush.
                if (unchecked(ReadTimerMilliseconds() - _earliestDueMilliseconds) < 0)
                    return;

                // Only the winner retires the arm. A producer win leaves the
                // timer under the pump's disarm authority.
                if (Interlocked.CompareExchange(ref _owner._state, Idle, arm) != arm)
                    return;

                _arm = Idle;
            }

            _owner._pump.Complete(signalled: false);
        }
    }
}
