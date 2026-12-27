using System.Threading;
using SharpLink.Abstractions;
using SharpLink.Server;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.UnitTests.Server;

public sealed partial class AdmissionControlTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public void ReservedDeadlineRearmPreservesTheRemainingBudgetAcrossAPause(bool pauseAfterChange)
    {
        var clock = new SharpLinkTimerChangeRaceTests.AdvancingOnChangeTimeProvider(
            TimeSpan.FromMilliseconds(499), changeNumber: 2, advanceAfterChange: pauseAfterChange);
        var wakes = 0;
        using var timer = clock.CreateTimer(_ => wakes++, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        var first = RpcDeadline.Create(TimeSpan.FromSeconds(1), clock);
        var second = RpcDeadline.Create(TimeSpan.FromMilliseconds(1500), clock);
        ResizableConcurrencyState.ArmReservedDeadlineTimer(timer, first, clock);
        clock.AdvanceScheduledTimers(TimeSpan.FromSeconds(1));

        // The second call is still live after the pause, with only 1 ms left.
        ResizableConcurrencyState.ArmReservedDeadlineTimer(timer, second, clock);
        Ensure(wakes == 1 && !second.IsExpired(clock) && clock.EarliestTimerTimestamp == second.Timestamp,
            "the remaining millisecond must still belong to the surviving call");
        clock.AdvanceScheduledTimers(TimeSpan.FromMilliseconds(1));
        Ensure(wakes == 2 && second.IsExpired(clock) && clock.EarliestTimerTimestamp == long.MaxValue,
            "a pause during rearm must not extend the surviving call's original deadline");
    }

    [Test]
    public void RepeatedReservedDeadlineArmPausesYieldToAFreshWake()
    {
        var clock = new ManualTimeProvider();
        var deadline = RpcDeadline.Create(TimeSpan.FromSeconds(1), clock);
        var wakes = 0;
        using var timer = new PausingAdmissionTimer(clock,
            clock.CreateTimer(_ => wakes++, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan));
        ResizableConcurrencyState.ArmReservedDeadlineTimer(timer, deadline, clock);
        clock.Advance(TimeSpan.Zero);
        Ensure(wakes == 1 && !deadline.IsExpired(clock) && clock.EarliestTimerTimestamp == long.MaxValue,
            "repeated pauses must yield to a fresh FIFO scan while the waiter is still live");
    }

    private sealed class PausingAdmissionTimer(ManualTimeProvider clock, ITimer inner) : ITimer
    {
        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime > TimeSpan.Zero)
                clock.AdvanceWithoutRunningTimers(TimeSpan.FromMilliseconds(100));
            return inner.Change(dueTime, period);
        }

        public void Dispose() => inner.Dispose();
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    [Test]
    [Arguments(500)]
    [Arguments(600)]
    public void ReservedDeadlineCrossedDuringRearmWakesTheNextWaiterImmediately(int pauseMs)
    {
        var clock = new SharpLinkTimerChangeRaceTests.AdvancingOnChangeTimeProvider(
            TimeSpan.FromMilliseconds(pauseMs), changeNumber: 2);
        var wakes = 0;
        using var timer = clock.CreateTimer(_ => wakes++, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        var first = RpcDeadline.Create(TimeSpan.FromSeconds(1), clock);
        var second = RpcDeadline.Create(TimeSpan.FromMilliseconds(1500), clock);
        ResizableConcurrencyState.ArmReservedDeadlineTimer(timer, first, clock);
        clock.AdvanceScheduledTimers(TimeSpan.FromSeconds(1));
        Ensure(wakes == 1 && !second.IsExpired(clock), "only the first waiter should be due");

        // The surviving waiter has 500 ms left when the scan starts to rearm.
        // Change pauses before the timer samples its own relative delay.
        ResizableConcurrencyState.ArmReservedDeadlineTimer(timer, second, clock);
        Ensure(second.IsExpired(clock) && clock.EarliestTimerTimestamp == clock.GetTimestamp(),
            "the crossed deadline must schedule a wake without another clock advance");
        clock.AdvanceScheduledTimers(TimeSpan.Zero);
        Ensure(wakes == 2 && clock.EarliestTimerTimestamp == long.MaxValue,
            "the immediate wake must replace the stale one-shot");
    }

    [Test]
    public void ReservedDeadlineTimerRoundsUpAndCapsEachSlice()
    {
        var clock = new ManualTimeProvider();
        using var timer = clock.CreateTimer(static _ => { }, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        var longWait = RpcDeadline.Create(SharpLinkTimer.MaximumDelay + TimeSpan.FromTicks(1), clock);
        ResizableConcurrencyState.ArmReservedDeadlineTimer(timer, longWait, clock);
        Ensure(clock.EarliestTimerTimestamp == SharpLinkTimer.MaximumDelay.Ticks,
            "the first slice must respect the maximum timer delay");
        clock.Advance(SharpLinkTimer.MaximumDelay);
        ResizableConcurrencyState.ArmReservedDeadlineTimer(timer, longWait, clock);
        Ensure(clock.EarliestTimerTimestamp == clock.GetTimestamp() + TimeSpan.TicksPerMillisecond,
            "a positive sub-millisecond remainder must round up to one millisecond");
    }

    private static async Task VerifyNativeDeadlineOrderingAsync(
        SharpLinkAdmissionController controller, AdmissionRequestContext context)
    {
        var limiter = controller.GlobalConcurrencyStateForTests!;
        var timeout = TimeSpan.FromSeconds(5);
        using var holder = (await controller.AcquireAsync(context, 1, false, default, default)).Lease!;
        using var first = RentPlainAdmissionCall(31);
        using var urgent = RentPlainAdmissionCall(32);
        using var last = RentPlainAdmissionCall(33);
        var head = controller.AcquireAsync(context, 12, true, default, default, queuedPlainCall: first);
        var deadline = RpcDeadline.Create(TimeSpan.FromMilliseconds(50), TimeProvider.System);
        var second = controller.AcquireAsync(context, 16, true, deadline, default, queuedPlainCall: urgent);
        var expired = await second.AsTask().WaitAsync(timeout);
        Ensure(deadline.IsExpired(TimeProvider.System) &&
               expired == AdmissionDecision.Reject("deadline", SharpLinkErrorCode.DeadlineExceeded) &&
               !head.IsCompleted && controller.QueuedBytes == 12 && limiter.WaitingCount == 1,
            "an earlier RPC deadline must wake behind a longer FIFO head without expiring either call early");

        var tail = controller.AcquireAsync(context, 20, true, default, default, queuedPlainCall: last);
        limiter.WakeReservedDeadlineTimerForTests();
        Ensure(!head.IsCompleted && !tail.IsCompleted && limiter.WaitingCount == 2 && controller.QueuedBytes == 32,
            "a stale wake must inspect current deadlines and leave both live requests queued");
        limiter.Resize(2);
        limiter.GrantWaitersAfterTargetCommit();
        var firstGrant = await head.AsTask().WaitAsync(timeout);
        Ensure(firstGrant.HasBoundLogicalPermit && !tail.IsCompleted && limiter.WaitingCount == 1 &&
               controller.QueuedBytes == 20 && controller.ActivePermits == 2,
            "a resize after expiry must grant only the first surviving FIFO waiter");
        limiter.Resize(1);
        first.ReleaseBoundLogicalAdmission();
        Ensure(!tail.IsCompleted && limiter.ActiveCount == 1, "shrinking must preserve the remaining holder");
        holder.Dispose();
        var lastGrant = await tail.AsTask().WaitAsync(timeout);
        Ensure(lastGrant.HasBoundLogicalPermit && limiter.ActiveCount == 1 && controller.QueuedCalls == 0 &&
               controller.QueuedBytes == 0, "the final grant must own exactly one permit and no queue charge");
    }

    private static async Task VerifyClaimedCancellationRetirementAsync(
        SharpLinkAdmissionController controller, AdmissionRequestContext context)
    {
        using var holder = (await controller.AcquireAsync(context, 1, false, default, default)).Lease!;
        using var canceled = RentPlainAdmissionCall(41);
        var pending = controller.AcquireAsync(context, 16, true, default, default, queuedPlainCall: canceled);
        var notification = canceled.TakeDeferredAdmissionCancellationForTests();
        Ensure(notification is ResizableConcurrencyState.IReservedWaiter,
            "the native queue node must receive cancellation directly without a second source");
        Ensure(canceled.TryCancel(ServerCallCancellationReason.RemoteCancel),
            "a caller must win its terminal gate before delivering the deferred notification");
        holder.Dispose();
        try
        {
            _ = await pending.AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            throw new Exception("a grant cannot overwrite an already claimed remote cancellation");
        }
        catch (OperationCanceledException)
        {
            Ensure(controller.ActivePermits == 0 && controller.QueuedCalls == 0,
                "a grant that beats notification must release its permit before publication");
        }

        using var nextHolder = (await controller.AcquireAsync(context, 1, false, default, default)).Lease!;
        using var next = RentPlainAdmissionCall(42);
        var nextWait = controller.AcquireAsync(context, 32, true, default, default, queuedPlainCall: next);
        notification.CancelFromDeferredCaller();
        Ensure(!nextWait.IsCompleted && controller.GlobalConcurrencyStateForTests!.WaitingCount == 1 &&
               controller.QueuedBytes == 32 && next.Reason == ServerCallCancellationReason.None,
            "an old notification must never remove a later generation");
        nextHolder.Dispose();
        var decision = await nextWait.AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Ensure(decision.HasBoundLogicalPermit && controller.ActivePermits == 1 && controller.QueuedBytes == 0,
            "the later generation must retain its grant");
    }

    private static async Task VerifyNativeCallerCancellationAsync(
        SharpLinkAdmissionController controller, AdmissionRequestContext context)
    {
        using var holder = (await controller.AcquireAsync(context, 1, false, default, default)).Lease!;
        CancellationToken prior = default;
        for (var i = 0; i < 2; i++)
        {
            using var call = RentPlainAdmissionCall(51 + i);
            using var caller = new CancellationTokenSource();
            var pending = controller.AcquireAsync(context, 32, true, default, caller.Token, queuedPlainCall: call);
            caller.Cancel();
            try
            {
                _ = await pending.ConfigureAwait(false);
                throw new Exception("explicit caller cancellation must surface");
            }
            catch (TaskCanceledException exception)
            {
                var token = exception.CancellationToken;
                Ensure(token.IsCancellationRequested && token != caller.Token && token != prior &&
                       controller.QueuedCalls == 0 && controller.QueuedBytes == 0 && controller.ActivePermits == 1,
                    "the escaped token must have a distinct canceled identity for every request");
                prior = token;
            }
        }
    }
}
