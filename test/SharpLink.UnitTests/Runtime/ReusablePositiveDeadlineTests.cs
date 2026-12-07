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
    public async Task AnEarlyDeliveryCannotLoseTheOnlyRemainingWake()
    {
        var clock = new ManualTimeProvider();
        var signal = new WakeupSignal();
        long ReadMilliseconds() => clock.GetTimestamp() / TimeSpan.TicksPerMillisecond;
        try
        {
            var pending = signal.WaitForReusablePositiveAsync(clock, TimeSpan.FromMilliseconds(5), ReadMilliseconds);
            var owner = CaptureOwner(signal);
            clock.Advance(TimeSpan.FromMilliseconds(3.5));
            var timer = CaptureTimer(owner);
            timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            Fire(owner);
            clock.Advance(TimeSpan.FromMilliseconds(1.5));
            Ensure(!pending.IsCompleted && clock.EarliestTimerTimestamp != long.MaxValue,
                "the early callback must rearm positively, not complete or lose the wait");
            clock.Advance(TimeSpan.FromMilliseconds(0.5));
            Ensure(pending.IsCompleted && !await pending, "after rounding up the remainder, the exact token expires once");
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
    public async Task NonSystemAndSubMillisecondWaitsKeepTheirExistingAuthorities()
    {
        var work = new Queue<IThreadPoolWorkItem>();
        var clock = new ManualTimeProvider();
        var signal = new WakeupSignal(work.Enqueue);
        var custom = signal.WaitForBatchAsync(clock, TimeSpan.FromMilliseconds(5), TimeSpan.FromMilliseconds(5),
            out var customReuses);
        Ensure(!customReuses && clock.CreatedTimerCount == 1, "custom clocks must keep their own exact generation timer");
        clock.Advance(TimeSpan.FromMilliseconds(5));
        Ensure(custom.IsCompleted && !await custom, "the custom clock still expires normally");

        var immediate = signal.WaitForBatchAsync(TimeProvider.System, TimeSpan.FromTicks(1), TimeSpan.FromMilliseconds(5),
            out var immediateReuses);
        Ensure(!immediateReuses && work.Count == 1, "sub-millisecond scheduling keeps the existing work item");
        work.Dequeue().Execute();
        Ensure(immediate.IsCompleted && !await immediate, "the pre-existing immediate work item still expires");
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
