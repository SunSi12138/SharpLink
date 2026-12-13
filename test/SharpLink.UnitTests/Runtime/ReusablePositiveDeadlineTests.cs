using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using SharpLink.Runtime;

namespace SharpLink.UnitTests.Runtime;

public sealed class ReusablePositiveDeadlineTests
{
    [Test]
    public async Task ADisarmedCallbackCannotExpireTheNewWaitBeforeItsOwnDuePoint()
    {
        var clock = new ManualTimeProvider();
        var signal = new WakeupSignal();
        long ReadMilliseconds() => clock.GetTimestamp() / TimeSpan.TicksPerMillisecond;
        try
        {
            var old = signal.WaitForReusablePositiveAsync(clock, TimeSpan.FromMilliseconds(5), ReadMilliseconds);
            var timer = CaptureOwner(signal);
            clock.Advance(TimeSpan.FromMilliseconds(1));
            signal.Signal();
            Ensure(old.IsCompleted && await old, "the producer must win the first wait");
            signal.DisarmReusablePositiveWait();
            Ensure(clock.EarliestTimerTimestamp == long.MaxValue, "the old scheduled timer must be disabled");

            var current = signal.WaitForReusablePositiveAsync(clock, TimeSpan.FromMilliseconds(12), ReadMilliseconds);
            Ensure(ReferenceEquals(timer, CaptureOwner(signal)) && clock.CreatedTimerCount == 1,
                "the next wait must reuse the same one-shot");
            Fire(timer);
            clock.Advance(TimeSpan.FromMilliseconds(4));
            Ensure(!current.IsCompleted, "the old callback and due point must not expire the newer wait");
            clock.Advance(TimeSpan.FromMilliseconds(8));
            Ensure(current.IsCompleted && !await current, "the newer wait expires at its own due point");
        }
        finally
        {
            signal.DisposeReusablePositiveWait();
        }

        Ensure(clock.ActiveTimerCount == 0, "shutdown must release the retained timer");
    }

    [Test]
    public async Task AChangePausedBeforeSamplingCannotLoseItsGenuineCallback()
    {
        var clock = new SharpLinkTimerChangeRaceTests.AdvancingOnChangeTimeProvider(TimeSpan.FromMilliseconds(2));
        var signal = new WakeupSignal();
        long ReadMilliseconds() => clock.GetTimestamp() / TimeSpan.TicksPerMillisecond;
        try
        {
            var wait = signal.WaitForReusablePositiveAsync(clock, TimeSpan.FromMilliseconds(5), ReadMilliseconds);
            var nativeDue = TimeSpan.FromMilliseconds(7).Ticks;
            Ensure(clock.EarliestTimerTimestamp == nativeDue, "the native clock was sampled after the 2 ms pause");
            clock.FireAfterAdvancingWithoutTimers(TimeSpan.FromMilliseconds(2));
            Ensure(!wait.IsCompleted && clock.FiniteChangeCount == 1 && clock.EarliestTimerTimestamp == nativeDue,
                "a stale callback at 4 ms must leave the genuine one-shot installed");
            clock.AdvanceScheduledTimers(TimeSpan.FromMilliseconds(3));
            Ensure(wait.IsCompleted && !await wait, "the genuine callback at 7 ms must not be discarded");
            await VerifyOldCallbackCanWakeOneDueBatchButNotItsSuccessorAsync();
        }
        finally
        {
            signal.DisposeReusablePositiveWait();
        }
    }

    private static async Task VerifyOldCallbackCanWakeOneDueBatchButNotItsSuccessorAsync()
    {
        var delay = TimeSpan.FromMilliseconds(5);
        var clock = new SharpLinkTimerChangeRaceTests.AdvancingOnChangeTimeProvider(
            TimeSpan.FromMilliseconds(2), changeNumber: 1);
        var signal = new WakeupSignal();
        long ReadMilliseconds() => clock.GetTimestamp() / TimeSpan.TicksPerMillisecond;
        try
        {
            var current = signal.WaitForReusablePositiveAsync(clock, delay, ReadMilliseconds);
            Ensure(clock.EarliestTimerTimestamp == TimeSpan.FromMilliseconds(7).Ticks,
                "Change samples at t=2, two milliseconds after the lower-bound sample");
            // An older delivery at t=6 is after the t=5 lower bound but before installed t=7.
            clock.FireAfterAdvancingWithoutTimers(TimeSpan.FromMilliseconds(4));
            Ensure(current.IsCompleted && !await current && clock.FiniteChangeCount == 1,
                "the lower bound permits this wake without moving the installed one-shot");

            var next = signal.WaitForReusablePositiveAsync(clock, delay, ReadMilliseconds);
            Ensure(clock.EarliestTimerTimestamp == TimeSpan.FromMilliseconds(11).Ticks,
                "the successor started at t=6 and has its own t=11 lower bound");
            // Model delivery of the previous arm's actual t=7 callback after the re-arm.
            clock.FireAfterAdvancingWithoutTimers(TimeSpan.FromMilliseconds(1));
            Ensure(!next.IsCompleted && clock.FiniteChangeCount == 2 &&
                clock.EarliestTimerTimestamp == TimeSpan.FromMilliseconds(11).Ticks,
                "the prior scheduled callback can neither wake nor rearm the successor");
            clock.AdvanceScheduledTimers(TimeSpan.FromMilliseconds(4));
            Ensure(next.IsCompleted && !await next, "the successor wakes at its own due point");
        }
        finally
        {
            signal.DisposeReusablePositiveWait();
        }
    }

    [Test]
    public async Task NativeDueBucketDoesNotBuyAnExtraTimerPeriod()
    {
        var clock = new ManualTimeProvider();
        var signal = new WakeupSignal();
        long ReadMilliseconds() => clock.GetTimestamp() / TimeSpan.TicksPerMillisecond;
        try
        {
            clock.Advance(TimeSpan.FromMilliseconds(0.75));
            var wait = signal.WaitForReusablePositiveAsync(clock, TimeSpan.FromMilliseconds(5), ReadMilliseconds);
            var owner = CaptureOwner(signal);
            var timer = CaptureTimer(owner);
            // Model TimerQueue consuming a one-shot at native tick 5 although
            // the high-resolution clock has seen only 4.25 ms since Change.
            timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            clock.Advance(TimeSpan.FromMilliseconds(4.25));
            Fire(owner);
            Ensure(wait.IsCompleted && !await wait, "the genuine timer callback can win at its native due tick");
            Ensure(clock.EarliestTimerTimestamp == long.MaxValue, "the genuine callback is not scheduled again");
        }
        finally
        {
            signal.DisposeReusablePositiveWait();
        }
    }

    [Test]
    [Arguments(1)]
    [Arguments(8)]
    public async Task APostChangePauseCannotExtendTheOriginalBatchWindow(int pauseMilliseconds)
    {
        var delay = TimeSpan.FromMilliseconds(5);
        var pause = TimeSpan.FromMilliseconds(pauseMilliseconds);
        var clock = new SharpLinkTimerChangeRaceTests.AdvancingOnChangeTimeProvider(pause, advanceAfterChange: true);
        var signal = new WakeupSignal();
        long ReadMilliseconds() => clock.GetTimestamp() / TimeSpan.TicksPerMillisecond;
        try
        {
            var wait = signal.WaitForReusablePositiveAsync(clock, delay, ReadMilliseconds);
            Ensure(clock.EarliestTimerTimestamp == delay.Ticks, "the 5 ms one-shot must already be installed when Change pauses");
            if (pause < delay)
            {
                clock.AdvanceScheduledTimers(delay - pause);
            }
            else
            {
                // Model a native one-shot already due and awaiting delivery.
                var owner = CaptureOwner(signal);
                CaptureTimer(owner).Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                clock.FireAfterAdvancingWithoutTimers(TimeSpan.Zero);
            }

            Ensure(wait.IsCompleted && !await wait && clock.FiniteChangeCount == 1,
                "a paused publication cannot buy another batch wait");
            Ensure(clock.EarliestTimerTimestamp == long.MaxValue, "no extra one-shot may remain after the installed due time");
        }
        finally
        {
            signal.DisposeReusablePositiveWait();
        }

        Ensure(clock.ActiveTimerCount == 0, "terminal disposal must release the one-shot");
    }

    [Test]
    public async Task EarlyStaleCallbackCannotMoveTheInstalledNativeDue()
    {
        // If the old callback rearms at t=2, simulate Change preempted until t=4
        // before the timer queue samples its clock. This would move due from 5 to 7.
        var clock = new SharpLinkTimerChangeRaceTests.AdvancingOnChangeTimeProvider(
            TimeSpan.FromMilliseconds(2), changeNumber: 2);
        var signal = new WakeupSignal();
        long ReadMilliseconds() => clock.GetTimestamp() / TimeSpan.TicksPerMillisecond;
        var delay = TimeSpan.FromMilliseconds(5);
        try
        {
            var wait = signal.WaitForReusablePositiveAsync(clock, delay, ReadMilliseconds);
            Ensure(clock.EarliestTimerTimestamp == delay.Ticks, "the first Change must install due at 5 ms");
            clock.FireAfterAdvancingWithoutTimers(TimeSpan.FromMilliseconds(2));

            Ensure(!wait.IsCompleted, "the early callback must not complete the current arm");
            Ensure(clock.FiniteChangeCount == 1 && clock.EarliestTimerTimestamp == delay.Ticks,
                $"the early callback moved the installed timeout from 5 ms to {TimeSpan.FromTicks(clock.EarliestTimerTimestamp).TotalMilliseconds} ms");
            clock.AdvanceScheduledTimers(TimeSpan.FromMilliseconds(3));
            Ensure(wait.IsCompleted && !await wait, "the untouched one-shot must expire at 5 ms");
        }
        finally
        {
            signal.DisposeReusablePositiveWait();
        }
    }

    [Test]
    public async Task SystemAndCustomWaitsKeepTheirSelectedTimerAuthorities()
    {
        var work = new Queue<IThreadPoolWorkItem>();
        var clock = new ManualTimeProvider();
        var signal = new WakeupSignal(work.Enqueue);
        var custom = signal.WaitForBatchAsync(clock, TimeSpan.FromMilliseconds(5), TimeSpan.FromMilliseconds(5),
            out var customReuses);
        Ensure(!customReuses && clock.CreatedTimerCount == 1, "custom clocks must keep their own exact generation timer");
        clock.Advance(TimeSpan.FromMilliseconds(5));
        Ensure(custom.IsCompleted && !await custom, "the custom clock still expires normally");

        foreach (var delay in new[] { TimeSpan.Zero, TimeSpan.FromTicks(1) })
        {
            var immediate = signal.WaitForBatchAsync(
                TimeProvider.System, delay, TimeSpan.FromMilliseconds(5), out var immediateReuses);
            Ensure(!immediateReuses && work.Count == 1, "zero and sub-millisecond scheduling keep the existing work item");
            work.Dequeue().Execute();
            Ensure(immediate.IsCompleted && !await immediate, "the pre-existing immediate work item still expires");
        }

        var positive = signal.WaitForBatchAsync(
            TimeProvider.System, TimeSpan.FromMilliseconds(2.75), TimeSpan.FromMilliseconds(5), out var positiveReuses);
        try
        {
            bool platformUsesNativeFence = OperatingSystem.IsWindowsVersionAtLeast(6, 2) && Environment.Version.Major == 10;
            Ensure(positiveReuses == platformUsesNativeFence, "the positive timer must use the selected platform path");
            Ensure(!await positive.AsTask().WaitAsync(TimeSpan.FromSeconds(5)),
                "the real System one-shot must complete even without a producer");
        }
        finally
        {
            signal.Signal();
            signal.DisposeReusablePositiveWait();
        }
    }

    private static object CaptureOwner(WakeupSignal signal) => typeof(WakeupSignal)
        .GetField("_reusablePositiveDeadline", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(signal)!;

    private static ITimer CaptureTimer(object owner) => (ITimer)owner.GetType()
        .GetField("_timer", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(owner)!;

    private static void Fire(object owner) => owner.GetType().GetMethod("Fire", BindingFlags.Instance | BindingFlags.NonPublic)!
        .Invoke(owner, null);

    private static void Ensure(bool condition, string message)
    {
        if (!condition)
            throw new Exception(message);
    }
}
