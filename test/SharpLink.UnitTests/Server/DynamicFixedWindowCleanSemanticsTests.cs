using System.Threading;
using System.Threading.RateLimiting;
using SharpLink.Server;

namespace SharpLink.UnitTests.Server;

public sealed class DynamicFixedWindowCleanSemanticsTests
{
    [Test]
    public void LimitOnlySuccessorSharesCounterAndPreservesProgramSnapshot()
    {
        var time = new ManualTimeProvider();
        using var source = CreateFixed(3, TimeSpan.FromSeconds(30), time);

        Ensure(Acquire(source), "source permit one must succeed");
        Ensure(Acquire(source), "source permit two must succeed");

        using var target = CreateFixed(1, TimeSpan.FromSeconds(30), time, source);
        source.CommitTransitionTo(target);
        target.FixedWindowForTests!.OnPublished();

        Ensure(source.FixedWindowForTests!.CounterIdentityForTests ==
               target.FixedWindowForTests.CounterIdentityForTests,
            "Fixed->Fixed successors must share one accounting counter");
        Ensure(target.FixedWindowForTests.ConsumedForTests == 2,
            "publication must not reset already consumed quota");
        Ensure(!Acquire(target), "newly captured policy must observe the immediate shrink");
        Ensure(Acquire(source), "an already captured source policy keeps its immutable limit view");
        Ensure(target.FixedWindowForTests.ConsumedForTests == 3,
            "old and new views must charge the exact same counter");
        Ensure(!Acquire(target), "the new policy must remain blocked after the old captured grant");
    }

    [Test]
    public void LimitIncreaseExposesOnlyTheDifferenceWithoutCreatingAnotherLedger()
    {
        var time = new ManualTimeProvider();
        using var source = CreateFixed(2, TimeSpan.FromSeconds(30), time);
        Ensure(Acquire(source), "source permit one must succeed");
        Ensure(Acquire(source), "source permit two must succeed");

        using var target = CreateFixed(3, TimeSpan.FromSeconds(30), time, source);
        source.CommitTransitionTo(target);
        target.FixedWindowForTests!.OnPublished();

        Ensure(Acquire(target), "limit two to three may expose exactly one additional permit");
        Ensure(!Acquire(target), "limit increase must not expose a fresh three-permit window");
        Ensure(target.FixedWindowForTests.ConsumedForTests == 3,
            "all three grants must be recorded by one counter");
    }

    [Test]
    public void WindowChangeActivatesAtTheNextOldNaturalBoundary()
    {
        var time = new ManualTimeProvider();
        using var source = CreateFixed(4, TimeSpan.FromSeconds(10), time);
        Ensure(Acquire(source), "source permit one must succeed");
        Ensure(Acquire(source), "source permit two must succeed");
        Ensure(Acquire(source), "source permit three must succeed");

        time.Advance(TimeSpan.FromSeconds(3));
        using var target = CreateFixed(5, TimeSpan.FromSeconds(20), time, source);
        source.CommitTransitionTo(target);
        target.FixedWindowForTests!.OnPublished();

        Ensure(target.FixedWindowForTests.HasPendingWindowForTests,
            "changed Window must be pending instead of re-anchoring the current window");
        Ensure(target.FixedWindowForTests.ActiveWindowForTests == TimeSpan.FromSeconds(10),
            "the old natural window must remain active until its boundary");
        Ensure(Acquire(target), "before the boundary the target view keeps the source limit");
        Ensure(!Acquire(target), "the current old window must remain exhausted");

        time.Advance(TimeSpan.FromSeconds(7).Subtract(TimeSpan.FromTicks(1)));
        Ensure(!Acquire(target), "changed Window must not activate one tick before the old boundary");
        time.Advance(TimeSpan.FromTicks(1));

        Ensure(target.FixedWindowForTests.ActiveWindowForTests == TimeSpan.FromSeconds(20),
            "the target Window must activate exactly at the old natural boundary");
        for (var index = 0; index < 5; index++)
            Ensure(Acquire(target), $"new-window permit {index + 1} must succeed");
        Ensure(!Acquire(target), "the new active limit must be enforced");
    }

    [Test]
    public void OldPolicyViewsConvergeWhenAChangedWindowActuallyActivates()
    {
        var time = new ManualTimeProvider();
        using var source = CreateFixed(2, TimeSpan.FromSeconds(10), time);
        Ensure(Acquire(source), "old window permit one must succeed");
        Ensure(Acquire(source), "old window permit two must succeed");

        using var target = CreateFixed(5, TimeSpan.FromSeconds(20), time, source);
        source.CommitTransitionTo(target);
        target.FixedWindowForTests!.OnPublished();
        time.Advance(TimeSpan.FromSeconds(10));

        for (var index = 0; index < 5; index++)
            Ensure(Acquire(source), $"old view must converge to the active target window at grant {index + 1}");
        Ensure(!Acquire(source),
            "after Window activation an old view must not maintain a parallel old-window ledger");
    }

    [Test]
    public void LatestWinningWindowTargetReplacesEarlierPendingTarget()
    {
        var time = new ManualTimeProvider();
        using var source = CreateFixed(1, TimeSpan.FromSeconds(30), time);
        Ensure(Acquire(source), "source window must be exhausted");

        using var first = CreateFixed(2, TimeSpan.FromSeconds(20), time, source);
        source.CommitTransitionTo(first);
        first.FixedWindowForTests!.OnPublished();
        using var second = CreateFixed(4, TimeSpan.FromSeconds(10), time, first);
        first.CommitTransitionTo(second);
        second.FixedWindowForTests!.OnPublished();

        time.Advance(TimeSpan.FromSeconds(30));
        Ensure(second.FixedWindowForTests.ActiveWindowForTests == TimeSpan.FromSeconds(10),
            "last winning pending Window must activate");
        Ensure(second.FixedWindowForTests.ActiveLimitForTests == 4,
            "last winning pending limit must activate with its Window");
        for (var index = 0; index < 4; index++)
            Ensure(Acquire(second), $"winning target permit {index + 1} must succeed");
        Ensure(!Acquire(second), "winning target limit must be enforced");
    }

    [Test]
    public void LosingCandidateConstructionCannotMutateTheLiveCounter()
    {
        var time = new ManualTimeProvider();
        using var source = CreateFixed(1, TimeSpan.FromSeconds(30), time);
        Ensure(Acquire(source), "source window must be exhausted");

        using (var losing = CreateFixed(5, TimeSpan.FromSeconds(30), time, source))
        {
            Ensure(source.FixedWindowForTests!.CounterIdentityForTests ==
                   losing.FixedWindowForTests!.CounterIdentityForTests,
                "candidate preparation may share lifecycle state without committing a target");
            Ensure(!Acquire(source), "uncommitted candidate must not expose its larger limit to live state");
        }

        Ensure(!Acquire(source), "disposing a losing candidate must leave live accounting unchanged");
    }

    [Test]
    public async Task QueuedAttemptRebindsOnlyAfterWinningTargetIsPublished()
    {
        var time = new ManualTimeProvider();
        using var source = CreateFixed(1, TimeSpan.FromSeconds(20), time);
        Ensure(Acquire(source), "source window must be exhausted");

        var queued = source.AcquireAsync(1, CancellationToken.None).AsTask();
        Ensure(!queued.IsCompleted && source.FixedWindowForTests!.WaitingCount == 1,
            "source waiter must queue on the shared counter");

        using var target = CreateFixed(3, TimeSpan.FromSeconds(20), time, source);
        source.CommitTransitionTo(target);
        Ensure(!queued.IsCompleted,
            "update-plan commit alone must not leak the winning limit into the live queue");

        target.FixedWindowForTests!.OnPublished();
        using var lease = await queued;
        Ensure(lease.IsAcquired,
            "a queued admission attempt may rebind to the latest published current-window limit");
        Ensure(target.FixedWindowForTests.QueuedLimitForTests == 3,
            "published Immediate limit must become authoritative for queued attempts");
        Ensure(target.FixedWindowForTests.ConsumedForTests == 2,
            "queued completion must charge the shared counter exactly once");
        await VerifyAdmissionWaiterOwnershipAsync();
        await VerifyAdmissionWaiterCacheRetirementAsync();
    }

    [Test]
    public async Task DetachedGrantCannotReuseWaiterUntilOldCallbackAndConsumerRetire()
    {
        var time = new ManualTimeProvider();
        var window = TimeSpan.FromSeconds(5);
        var timeout = TimeSpan.FromSeconds(10);
        using var view = CreateFixed(1, window, time);
        using var oldCaller = new CancellationTokenSource();
        using var oldCallback = new ManualResetEventSlim();
        using var grantNeedsJoin = new ManualResetEventSlim();
        using var leaveCallback = new ManualResetEventSlim();
        Ensure(Acquire(view), "consume the initial permit");

        var first = view.AcquireAsyncForAdmission(oldCaller.Token);
        var receiptNodeField = typeof(ValueTask<RateLimitLease>).GetField("_obj",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        object Node(ValueTask<RateLimitLease> receipt) => receiptNodeField.GetValue(receipt)!;
        var firstNode = Node(first);
        AdmissionRateState.BeforeOldCallbackProbe = node =>
        {
            if (!ReferenceEquals(firstNode, node))
                return;
            oldCallback.Set();
            Ensure(leaveCallback.Wait(timeout), "release the old callback");
        };
        AdmissionRateState.BeforeJoiningOldCallbackProbe = node =>
        {
            if (ReferenceEquals(firstNode, node))
                grantNeedsJoin.Set();
        };

        var cancel = Task.Factory.StartNew(() => oldCaller.Cancel(), CancellationToken.None,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);
        Task? advance = null;
        try
        {
            Ensure(oldCallback.Wait(timeout), "the real old cancellation callback is still running");
            advance = Task.Factory.StartNew(() => time.Advance(window), CancellationToken.None,
                TaskCreationOptions.LongRunning, TaskScheduler.Default);
            Ensure(grantNeedsJoin.Wait(timeout), "the detached grant must join the old callback");
            Ensure(view.WaitingCount == 0 && view.RetainedFixedWaitersForTests == 0 && !first.IsCompleted,
                "the producer detached but neither published nor cached the node before old callback retirement");

            var second = view.AcquireAsyncForAdmission(CancellationToken.None);
            Ensure(!ReferenceEquals(firstNode, Node(second)) && !second.IsCompleted && view.WaitingCount == 1,
                "while the old callback is held, a new borrower cannot rent that node");

            leaveCallback.Set();
            await cancel.WaitAsync(timeout);
            await advance.WaitAsync(timeout);
            Ensure(first.IsCompletedSuccessfully && view.RetainedFixedWaitersForTests == 0,
                "old callback retired, but publication alone cannot cache an unconsumed result");
            using (var grant = await first)
                Ensure(grant.IsAcquired, "the detached grant wins before old cancellation can find it");

            var third = view.AcquireAsyncForAdmission(CancellationToken.None);
            Ensure(ReferenceEquals(firstNode, Node(third)) && view.WaitingCount == 2 && !third.IsCompleted,
                "only after physical retirement and consumption may the same node become the third borrower");
            time.Advance(window);
            using (var grant = await second)
                Ensure(grant.IsAcquired && !third.IsCompleted, "the new node preserves FIFO");
            time.Advance(window);
            using (var grant = await third)
                Ensure(grant.IsAcquired, "old cancellation does not cancel the reused node");
        }
        finally
        {
            leaveCallback.Set();
            await cancel.WaitAsync(timeout);
            if (advance is not null)
                await advance.WaitAsync(timeout);
            AdmissionRateState.BeforeOldCallbackProbe = null;
            AdmissionRateState.BeforeJoiningOldCallbackProbe = null;
        }
    }

    private static async Task VerifyAdmissionWaiterOwnershipAsync()
    {
        var time = new ManualTimeProvider();
        var window = TimeSpan.FromSeconds(5);
        using var source = CreateFixed(1, window, time);
        Ensure(Acquire(source), "consume the source window");
        using var oldCaller = new CancellationTokenSource();
        var first = source.AcquireAsyncForAdmission(oldCaller.Token);
        Ensure(!first.IsCompleted && source.WaitingCount == 1, "admission must physically wait for quota");

        time.Advance(window);
        Ensure(first.IsCompletedSuccessfully && source.RetainedFixedWaitersForTests == 0,
            "do not retain a publication before its single consumer releases it");
        using (var grant = await first)
            Ensure(grant.IsAcquired, "the old generation must still receive its grant");
        Ensure(source.RetainedFixedWaitersForTests == 1, "fenced successful wait must be reusable");

        using var target = CreateFixed(1, window, time, source);
        source.CommitTransitionTo(target);
        target.OnPublished();
        source.Dispose();
        Ensure(target.RetainedFixedWaitersForTests == 1, "retiring an old view must keep the surviving counter");

        using var newCaller = new CancellationTokenSource();
        var reused = target.AcquireAsyncForAdmission(newCaller.Token);
        var raw = target.AcquireAsync(1);
        Ensure(ReferenceEquals(raw.AsTask(), raw.AsTask()), "ordinary RateLimiter must still return its Task-backed receipt");
        Ensure(target.RetainedFixedWaitersForTests == 0 && target.WaitingCount == 2,
            "reuse must take the old node and share FIFO with the raw RateLimiter entry");
        oldCaller.Cancel();
        Ensure(!reused.IsCompleted && target.WaitingCount == 2,
            "an old registration must not touch a reused node or detach the newer request");

        time.Advance(window);
        using (var grant = await reused)
            Ensure(grant.IsAcquired && !raw.IsCompleted, "only the oldest request receives the next rate permit");
        time.Advance(window);
        using (var grant = await raw)
            Ensure(grant.IsAcquired && target.RetainedFixedWaitersForTests == 1,
                "the subsequent raw grant must remain independent and not enter the admission cache");

        using var canceledCaller = new CancellationTokenSource();
        var canceled = target.AcquireAsyncForAdmission(canceledCaller.Token);
        canceledCaller.Cancel();
        try
        {
            using var unexpected = await canceled;
            throw new InvalidOperationException("a canceled admission waiter must not produce a grant");
        }
        catch (OperationCanceledException error) when (error.CancellationToken == canceledCaller.Token) { }
        Ensure(target.WaitingCount == 0 && target.RetainedFixedWaitersForTests == 0,
            "a canceled waiter must detach, keep its token, and not be retained");

        using var lateRegistration = new CancellationTokenSource();
        target.BeforeFixedWaiterRegistrationForTests = () => time.Advance(window);
        try
        {
            var publishedBeforeRegistration = target.AcquireAsyncForAdmission(lateRegistration.Token);
            Ensure(publishedBeforeRegistration.IsCompletedSuccessfully,
                "the next window must actually publish before the registration is installed");
            using var grant = await publishedBeforeRegistration;
            Ensure(grant.IsAcquired && target.RetainedFixedWaitersForTests == 0,
                "early publication must leave registration teardown to its original caller, without caching");
            lateRegistration.Cancel();
            Ensure(target.WaitingCount == 0, "late registration cleanup must not create or detach another wait");
        }
        finally
        {
            target.BeforeFixedWaiterRegistrationForTests = null;
        }
    }

    private static async Task VerifyAdmissionWaiterCacheRetirementAsync()
    {
        const int count = 18;
        var time = new ManualTimeProvider();
        var window = TimeSpan.FromSeconds(5);
        using var view = CreateFixed(count, window, time);
        for (var index = 0; index < count; index++)
            Ensure(Acquire(view), "consume the original window");
        var waiters = new ValueTask<RateLimitLease>[count];
        for (var index = 0; index < count; index++)
            waiters[index] = view.AcquireAsyncForAdmission(CancellationToken.None);
        Ensure(view.WaitingCount == count, "each of the actual waiters must be queued");
        time.Advance(window);

        for (var index = 0; index < count - 1; index++)
        {
            using var grant = await waiters[index];
            Ensure(grant.IsAcquired, "the replenishment must transfer an actual grant");
        }
        Ensure(view.RetainedFixedWaitersForTests == 16, "retained waiters must be bounded");
        view.Dispose();
        using var late = await waiters[count - 1];
        Ensure(late.IsAcquired && view.RetainedFixedWaitersForTests == 0,
            "the last view must empty the cache but still allow a real late consumer to recover its grant");
    }

    private static AdmissionRateState CreateFixed(
        int permitLimit,
        TimeSpan window,
        TimeProvider timeProvider,
        AdmissionRateState? source = null)
    {
        var rule = new SharpLinkAdmissionRuleOptions();
        rule.UseFixedWindow(options =>
        {
            options.PermitLimit = permitLimit;
            options.Window = window;
        });
        return AdmissionRateState.Create(rule, timeProvider, source);
    }

    private static bool Acquire(RateLimiter limiter)
    {
        using var lease = limiter.AttemptAcquire(1);
        return lease.IsAcquired;
    }

    private static void Ensure(bool condition, string scenario)
    {
        if (!condition)
            throw new Exception($"assert failed: {scenario}");
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private readonly object _gate = new();
        private readonly List<ManualTimer> _timers = [];
        private long _timestamp;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Volatile.Read(ref _timestamp);

        public override DateTimeOffset GetUtcNow()
            => DateTimeOffset.UnixEpoch.AddTicks(GetTimestamp());

        public void Advance(TimeSpan delta)
        {
            if (delta < TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(delta));

            List<ManualTimer> due;
            lock (_gate)
            {
                _timestamp = checked(_timestamp + delta.Ticks);
                due = [];
                foreach (var timer in _timers)
                    if (timer.TakeIfDueLocked(_timestamp))
                        due.Add(timer);
            }

            foreach (var timer in due)
                timer.Invoke();
        }

        public override ITimer CreateTimer(
            TimerCallback callback,
            object? state,
            TimeSpan dueTime,
            TimeSpan period)
        {
            ArgumentNullException.ThrowIfNull(callback);
            var timer = new ManualTimer(this, callback, state);
            lock (_gate)
                _timers.Add(timer);
            timer.Change(dueTime, period);
            return timer;
        }

        private bool Change(ManualTimer timer, TimeSpan dueTime, TimeSpan period)
        {
            lock (_gate)
            {
                if (timer.IsDisposed)
                    return false;
                timer.DueTimestamp = dueTime == Timeout.InfiniteTimeSpan
                    ? long.MaxValue
                    : checked(_timestamp + Math.Max(0, dueTime.Ticks));
                timer.PeriodTicks = period == Timeout.InfiniteTimeSpan
                    ? 0
                    : Math.Max(1, period.Ticks);
                return true;
            }
        }

        private void Remove(ManualTimer timer)
        {
            lock (_gate)
            {
                timer.IsDisposed = true;
                timer.DueTimestamp = long.MaxValue;
                _timers.Remove(timer);
            }
        }

        private sealed class ManualTimer(
            ManualTimeProvider owner,
            TimerCallback callback,
            object? state) : ITimer
        {
            internal long DueTimestamp = long.MaxValue;
            internal long PeriodTicks;
            internal bool IsDisposed;

            public bool Change(TimeSpan dueTime, TimeSpan period)
                => owner.Change(this, dueTime, period);

            internal bool TakeIfDueLocked(long now)
            {
                if (IsDisposed || DueTimestamp > now)
                    return false;
                DueTimestamp = PeriodTicks == 0
                    ? long.MaxValue
                    : checked(DueTimestamp + PeriodTicks);
                return true;
            }

            internal void Invoke() => callback(state);

            public void Dispose() => owner.Remove(this);

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
