using SharpLink.Server;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.UnitTests.Server;

public class AdmissionDeadlineWaitArbitrationTests
{
    [Test]
    [Arguments(15, 8)]
    [Arguments(15, 16)]
    [Arguments(10, 8)]
    [Arguments(9, 8)]
    public async Task QueueStartDeterminesTheEarlierLimitEvenIfTimerSetupStalls(int rpcRemainingMs, int stallMs)
    {
        // Cross the signed timestamp boundary during setup. The timer itself
        // runs on the backing clock, whose zero is the start of the RPC.
        var provider = new FailingTimerProvider(timestampOrigin: long.MaxValue - TimeSpan.FromMilliseconds(9).Ticks);
        var options = new SharpLinkAdmissionControlOptions
        {
            MaxQueuedCalls = 1,
            MaxQueuedBytes = 128,
            MaxQueueDelay = TimeSpan.FromMilliseconds(10)
        };
        options.Global.UseConcurrency(1);
        await using var controller = SharpLinkAdmissionController.Create(options, [], provider);
        var context = new SharpLinkAdmissionContext(1, 2, RpcMethodKind.Unary, "connection", null, null);
        using var holder = (await controller.AcquireAsync(context, 1, false, CancellationToken.None)).Lease
            ?? throw new InvalidOperationException("The holder must occupy the only permit.");

        const int beforeQueueMs = 4;
        var deadline = RpcDeadline.Create(TimeSpan.FromMilliseconds(beforeQueueMs + rpcRemainingMs), provider);
        provider.Advance(TimeSpan.FromMilliseconds(beforeQueueMs));
        int reads = 0;
        provider.BeforeTimestampRead = () =>
        {
            if (++reads == 2)
                provider.Advance(TimeSpan.FromMilliseconds(stallMs));
        };
        var pending = controller.AcquireAsync(context, 64, true, deadline, CancellationToken.None).AsTask();
        provider.BeforeTimestampRead = null;
        var due = provider.EarliestTimerTimestamp;

        // Let both candidate deadlines pass so a late timer still settles the
        // request and the original winner can be checked independently.
        provider.Advance(TimeSpan.FromMilliseconds(20));
        var rejected = await pending.WaitAsync(TimeSpan.FromSeconds(5));
        var expected = rpcRemainingMs <= 10
            ? AdmissionDecision.Reject("deadline", SharpLinkErrorCode.DeadlineExceeded)
            : AdmissionDecision.Reject("concurrency", "global");
        Ensure(rejected == expected, "the earlier limit at queue entry must win, with ties going to the RPC");
        var waitMs = Math.Min(10, rpcRemainingMs);
        var expectedDue = stallMs >= waitMs ? long.MaxValue : TimeSpan.FromMilliseconds(beforeQueueMs + waitMs).Ticks;
        Ensure(due == expectedDue, "timer setup must consume elapsed time from the winning budget");
        Ensure(controller.QueuedCalls == 0 && controller.QueuedBytes == 0 && controller.ActivePermits == 1 &&
            controller.GlobalConcurrencyStateForTests!.WaitingCount == 0 && provider.ActiveTimers == 0,
            "expiry must retire the timer, waiter and queue charge while preserving the holder");
    }

    [Test]
    public async Task ExpiredDeadlineShouldWinLaterCallerCancellationWithoutTimerCallback()
    {
        var timeProvider = new ManualTimeProvider();
        var options = new SharpLinkAdmissionControlOptions
        {
            MaxQueuedCalls = 1,
            MaxQueuedBytes = 1024,
            MaxQueueDelay = TimeSpan.FromSeconds(10)
        };
        options.Global.UseConcurrency(1);
        await using var controller = SharpLinkAdmissionController.Create(options, [], timeProvider);
        var context = new SharpLinkAdmissionContext(
            1,
            2,
            RpcMethodKind.Unary,
            "connection",
            authenticationContext: null,
            metadata: null);
        var first = await controller.AcquireAsync(
            context,
            retainedBytes: 1,
            allowQueue: true,
            CancellationToken.None);
        Ensure(first.IsAcquired, "the first call must hold the admission permit");

        using var callerCancellation = new CancellationTokenSource();
        var deadline = RpcDeadline.Create(TimeSpan.FromSeconds(5), timeProvider);
        var pending = controller.AcquireAsync(
            context,
            retainedBytes: 64,
            allowQueue: true,
            deadline,
            callerCancellation.Token);
        Ensure(!pending.IsCompleted, "the second call must be blocked in admission");

        timeProvider.AdvanceWithoutRunningTimers(TimeSpan.FromSeconds(5));
        callerCancellation.Cancel();

        var rejected = await pending;
        Ensure(!rejected.IsAcquired &&
               rejected.ErrorCode == SharpLinkErrorCode.DeadlineExceeded &&
               rejected.Reason == "deadline",
            "the expired frozen deadline must win over later caller cancellation");
        Ensure(controller.QueuedCalls == 0 && controller.QueuedBytes == 0,
            "deadline arbitration must release all admission queue accounting");
        Ensure(controller.ActivePermits == 1,
            "deadline arbitration must not steal the permit held by the first call");

        first.Lease!.Dispose();
        Ensure(controller.ActivePermits == 0,
            "disposing the first admission lease must release the final permit");

        await VerifyTimerArmFailureDoesNotKeepTheQueueSlotAsync();
        foreach (var policy in new[] { "fixed", "token", "sliding" })
        {
            await VerifyRateArmFailureDoesNotKeepTheWaiterAsync(policy, failCreate: true);
            await VerifyRateArmFailureDoesNotKeepTheWaiterAsync(policy, failCreate: false);
        }
        await VerifyRateArmFailureDoesNotKeepTheWaiterAsync("fixed", failCreate: false, keepEarlierWaiter: true);
        await VerifyClockFailuresDoNotStrandAPartitionAsync();
        await VerifyQueueCleanupFailureDoesNotLoseAGrantedLeaseAsync(failClock: true, failDispose: false);
    }

    private static async Task VerifyTimerArmFailureDoesNotKeepTheQueueSlotAsync()
    {
        var provider = new FailingTimerProvider();
        var options = new SharpLinkAdmissionControlOptions
        {
            MaxQueuedCalls = 1,
            MaxQueuedBytes = 128,
            MaxQueueDelay = TimeSpan.FromSeconds(5)
        };
        options.Global.UseConcurrency(1);
        await using var controller = SharpLinkAdmissionController.Create(options, [], provider);
        var context = new SharpLinkAdmissionContext(1, 2, RpcMethodKind.Unary, "connection", null, null);
        using var holder = (await controller.AcquireAsync(context, 1, allowQueue: true, CancellationToken.None)).Lease
            ?? throw new InvalidOperationException("The original holder must occupy the permit.");

        provider.FailNextArm();
        try
        {
            _ = await controller.AcquireAsync(context, 64, allowQueue: true, CancellationToken.None);
            throw new InvalidOperationException("The scripted queue timer arm must fail.");
        }
        catch (InvalidOperationException exception) when (ReferenceEquals(provider.Failure, exception)) { }

        int queued = controller.QueuedCalls;
        long retained = controller.QueuedBytes;
        int permits = controller.ActivePermits;
        // On the regressed path only, undo the one known test charge after
        // sampling so controller teardown can report the assertion, not time out.
        if (queued == 1 && retained == 64)
            controller.Kernel.ReleaseQueue(64);
        Ensure(queued == 0 && retained == 0 && permits == 1,
            $"a failed wait arm retained queue state: calls={queued}, bytes={retained}, permits={permits}");

        var recovery = controller.AcquireAsync(context, 32, allowQueue: true, CancellationToken.None).AsTask();
        Ensure(!recovery.IsCompleted && controller.QueuedCalls == 1 && controller.QueuedBytes == 32,
            "another request must be able to use the original queue slot while the holder is still active");
        holder.Dispose();
        using (var admitted = (await recovery.WaitAsync(TimeSpan.FromSeconds(5))).Lease)
        {
            Ensure(admitted is not null && controller.ActivePermits == 1 &&
                controller.QueuedCalls == 0 && controller.QueuedBytes == 0 && provider.ActiveTimers == 0,
                "recovery must acquire the original permit and retire the real wait timer");
        }
        Ensure(controller.ActivePermits == 0, "recovery must return the final permit");
    }

    private static async Task VerifyRateArmFailureDoesNotKeepTheWaiterAsync(
        string policy,
        bool failCreate,
        bool keepEarlierWaiter = false)
    {
        var provider = new FailingTimerProvider(wrapRateTimers: true);
        var window = TimeSpan.FromSeconds(4);
        var options = new SharpLinkAdmissionControlOptions
        {
            MaxQueuedCalls = 2,
            MaxQueuedBytes = 128,
            MaxQueueDelay = TimeSpan.FromSeconds(20)
        };
        switch (policy)
        {
            case "fixed":
                options.Global.UseFixedWindow(rate =>
                {
                    rate.PermitLimit = 1;
                    rate.Window = window;
                });
                break;
            case "token":
                options.Global.UseTokenBucket(rate =>
                {
                    rate.TokenLimit = 1;
                    rate.TokensPerPeriod = 1;
                    rate.ReplenishmentPeriod = window;
                });
                break;
            default:
                options.Global.UseSlidingWindow(rate =>
                {
                    rate.PermitLimit = 1;
                    rate.Window = window;
                    rate.SegmentsPerWindow = 2;
                });
                break;
        }

        await using var controller = SharpLinkAdmissionController.Create(options, [], provider);
        var limiter = controller.GlobalRateStateForTests!;
        var context = new SharpLinkAdmissionContext(1, 2, RpcMethodKind.Unary, "connection", null, null);
        using var first = (await controller.AcquireAsync(
            context, 1, allowQueue: false, CancellationToken.None)).Lease;
        Ensure(first is not null, "the first call must consume the only permit for this rate window");
        first!.Dispose();

        Task<AdmissionDecision>? earlier = null;
        if (keepEarlierWaiter)
        {
            earlier = controller.AcquireAsync(context, 32, allowQueue: true, CancellationToken.None).AsTask();
            Ensure(!earlier.IsCompleted && limiter.WaitingCount == 1,
                "the older waiter must remain linked when its timer is rearmed");
        }

        provider.FailNextRateArm(failCreate);
        Exception? observed = null;
        try
        {
            _ = await controller.AcquireAsync(context, 64, allowQueue: true, CancellationToken.None);
        }
        catch (InvalidOperationException exception)
        {
            observed = exception;
        }

        Ensure(ReferenceEquals(observed, provider.RateArmFailure), "the original rate timer exception must be surfaced");
        int expected = earlier is null ? 0 : 1;
        Ensure(limiter.WaitingCount == expected && controller.QueuedCalls == expected &&
            controller.QueuedBytes == expected * 32 && controller.ActivePermits == 0,
            "a failed rate arm must unlink only its own waiter and release its queue charge");

        var recovery = earlier ??
            controller.AcquireAsync(context, 32, allowQueue: true, CancellationToken.None).AsTask();
        Ensure(!recovery.IsCompleted && limiter.WaitingCount == 1 && controller.QueuedCalls == 1,
            "a live request must still be queued until the real replenishment");
        provider.Advance(window);
        using (var accepted = (await recovery.WaitAsync(TimeSpan.FromSeconds(5))).Lease)
        {
            Ensure(accepted is not null && limiter.WaitingCount == 0 && controller.QueuedCalls == 0 &&
                controller.QueuedBytes == 0 && controller.ActivePermits == 1,
                "the real queued request must receive the first available grant and release its queue charge");
        }
        Ensure(controller.ActivePermits == 0, "the recovered grant must drain");
    }

    private static async Task VerifyClockFailuresDoNotStrandAPartitionAsync()
    {
        var provider = new FailingTimerProvider();
        var idleTimeout = TimeSpan.FromSeconds(5);
        string key = "B";
        var options = new SharpLinkAdmissionControlOptions
        {
            MaxQueuedCalls = 1,
            MaxQueuedBytes = 128,
            MaxQueueDelay = idleTimeout
        };
        options.Global.UseConcurrency(1);
        options.UsePartition(
            _ => key,
            partition =>
            {
                partition.MaxPartitions = 2;
                partition.IdleTimeout = idleTimeout;
                partition.UseConcurrency(1);
            });
        await using var controller = SharpLinkAdmissionController.Create(options, [], provider);
        var context = new SharpLinkAdmissionContext(1, 2, RpcMethodKind.Unary, "connection", null, null);
        (await controller.AcquireAsync(context, 1, allowQueue: false, CancellationToken.None))
            .Lease!.Dispose();
        key = "A";
        using var holder = (await controller.AcquireAsync(context, 1, allowQueue: false, CancellationToken.None))
            .Lease ?? throw new InvalidOperationException("The original partition must hold the global permit.");

        key = "B";
        provider.FailNextTwoClockReads();
        Exception? observed = null;
        try
        {
            _ = await controller.AcquireAsync(context, 64, allowQueue: true, CancellationToken.None);
        }
        catch (InvalidOperationException exception)
        {
            observed = exception;
        }

        Ensure(provider.ClockFailuresRemaining == 0 && ReferenceEquals(observed, provider.InitializationFailure),
            "both clock reads must fail, but the initialization exception instance must win");
        Ensure(controller.QueuedCalls == 0 && controller.QueuedBytes == 0 && controller.ActivePermits == 1,
            "double failure must return the queue charge without touching the original permit");

        // The first healthy sample starts the idle period. Do not reset B's state early.
        provider.Advance(idleTimeout);
        key = "C";
        var before = await controller.AcquireAsync(context, 1, allowQueue: false, CancellationToken.None);
        Ensure(before.Reason == "partition_capacity" && controller.ActivePartitions == 2,
            "the first healthy sample must not permit immediate eviction");
        provider.Advance(idleTimeout - TimeSpan.FromTicks(1));
        var justBefore = await controller.AcquireAsync(context, 1, allowQueue: false, CancellationToken.None);
        Ensure(justBefore.Reason == "partition_capacity", "the partition must retain its full idle interval");

        provider.Advance(TimeSpan.FromTicks(1));
        var replacement = await controller.AcquireAsync(context, 1, allowQueue: false, CancellationToken.None);
        Ensure(!replacement.IsAcquired && replacement.Reason == "concurrency" && replacement.Scope == "global" &&
            controller.ActivePartitions == 2 && controller.ActivePermits == 1,
            "the idle B must be evicted at equality; only A's real permit can still prevent C from running");

        holder.Dispose();
        using (var admitted = (await controller.AcquireAsync(context, 1, allowQueue: false, CancellationToken.None)).Lease)
        {
            Ensure(admitted is not null && controller.ActivePermits == 1, "C must now reuse the global permit");
        }
        Ensure(controller.ActivePermits == 0 && provider.ActiveTimers == 0,
            "the fault and recovery must not leak the permit or a wait timer");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public Task QueueTimerDisposeFailureReturnsAcceptedPermitAndPreservesEarlierFault(bool failClock)
        => VerifyQueueCleanupFailureDoesNotLoseAGrantedLeaseAsync(failClock, failDispose: true);

    private static async Task VerifyQueueCleanupFailureDoesNotLoseAGrantedLeaseAsync(bool failClock, bool failDispose)
    {
        var provider = new FailingTimerProvider();
        var idleTimeout = TimeSpan.FromSeconds(5);
        string key = "original";
        var options = new SharpLinkAdmissionControlOptions
        {
            MaxQueuedCalls = 1,
            MaxQueuedBytes = 128,
            MaxQueueDelay = idleTimeout
        };
        options.Global.UseConcurrency(1);
        options.UsePartition(
            _ => key,
            partition =>
            {
                partition.MaxPartitions = 1;
                partition.IdleTimeout = idleTimeout;
                partition.UseConcurrency(1);
            });
        var controller = SharpLinkAdmissionController.Create(options, [], provider);
        var limiter = controller.GlobalConcurrencyStateForTests!;
        var context = new SharpLinkAdmissionContext(1, 2, RpcMethodKind.Unary, "connection", null, null);
        var durationFailure = new InvalidOperationException("queue duration clock failure after acceptance");
        provider.FailQueueTimerDispose = failDispose;

        try
        {
            // A real physical holder that doesn't sample the partition clock when
            // released, so the next reads belong solely to the resumed waiter.
            using var holder = limiter.AttemptAcquire(1);
            Ensure(holder.IsAcquired, "the holder must occupy the actual global limiter");

            var pending = controller.AcquireAsync(context, 64, allowQueue: true, CancellationToken.None).AsTask();
            Ensure(!pending.IsCompleted && controller.QueuedCalls == 1 && controller.QueuedBytes == 64 &&
                controller.ActivePermits == 0 && limiter.ActiveCount == 1 && limiter.WaitingCount == 1 &&
                controller.ActivePartitions == 1 && provider.ActiveTimers == 1,
                "the request must own a partition reference and a real armed, queued limiter wait");

            int reads = 0;
            bool observedRawGrant = false;
            bool observedAcceptedGrant = false;
            bool observedFaultingPartitionRelease = false;
            provider.BeforeTimestampRead = () =>
            {
                switch (++reads)
                {
                    case 1:
                        observedRawGrant = limiter.ActiveCount == 1 && limiter.WaitingCount == 0 &&
                            controller.ActivePermits == 0 && controller.QueuedCalls == 1;
                        break;
                    case 2:
                        observedAcceptedGrant = limiter.ActiveCount == 1 && limiter.WaitingCount == 0 &&
                            controller.ActivePermits == 1 && controller.QueuedCalls == 0 &&
                            controller.QueuedBytes == 0 && provider.ActiveTimers == 1;
                        if (failClock)
                            throw durationFailure;
                        break;
                    case 3:
                        // A secondary partition cleanup failure must not replace
                        // the first error or skip final permit accounting.
                        observedFaultingPartitionRelease = limiter.ActiveCount == 0 &&
                            controller.ActivePermits == 1 && provider.ActiveTimers == 0;
                        throw provider.CleanupFailure;
                }
            };

            holder.Dispose();
            Exception? observed = null;
            try
            {
                var result = await pending.WaitAsync(TimeSpan.FromSeconds(5));
                result.Lease?.Dispose();
            }
            catch (InvalidOperationException exception)
            {
                observed = exception;
            }
            finally
            {
                provider.BeforeTimestampRead = null;
            }

            Ensure(observedRawGrant && observedAcceptedGrant &&
                   ReferenceEquals(observed, failClock ? durationFailure : provider.TimerDisposeFailure) &&
                   provider.TimerDisposeAttempts == (failDispose ? 1 : 0),
                "the first failure after acceptance must survive timer disposal and partition cleanup");
            Ensure(controller.QueuedCalls == 0 && controller.QueuedBytes == 0 && provider.ActiveTimers == 0,
                "the fault must release the queue slot, retained bytes and actual timer");
            Ensure(controller.ActivePermits == 0 && limiter.ActiveCount == 0 && limiter.WaitingCount == 0,
                "a queue cleanup fault after Accept must return the accepted permit");
            Ensure(observedFaultingPartitionRelease,
                "the distinct partition cleanup fault must occur after physical release and not mask the first fault");

            key = "replacement";
            var tooSoon = await controller.AcquireAsync(context, 1, allowQueue: false, CancellationToken.None);
            Ensure(tooSoon.Reason == "partition_capacity",
                "the first healthy sample must start the original partition's full idle window");
            provider.Advance(idleTimeout);
            using var replacement = (await controller.AcquireAsync(context, 1, allowQueue: false, CancellationToken.None)).Lease;
            Ensure(replacement is not null && controller.ActivePartitions == 1 && controller.ActivePermits == 1,
                "after idle equality the original partition must be evictable and the same permit reusable");
        }
        finally
        {
            // The expected stock failure leaks a lease that the test cannot
            // dispose. Report the assertion instead of waiting on it forever.
            if (controller.ActivePermits == 0 && controller.QueuedCalls == 0)
                await controller.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            else
                controller.StopAccepting();
        }
    }

    private sealed class FailingTimerProvider(bool wrapRateTimers = false, long timestampOrigin = 0) : TimeProvider
    {
        private readonly ManualTimeProvider _clock = new();
        private int _failNextArm;
        private int _rateArmFault;
        private int _clockFailuresRemaining;
        internal InvalidOperationException InitializationFailure { get; } = new("queue initialization clock failure");
        internal InvalidOperationException CleanupFailure { get; } = new("partition cleanup clock failure");
        internal InvalidOperationException Failure { get; } = new("queue timer factory failure");
        internal InvalidOperationException RateArmFailure { get; } = new("limiter timer arm failure");
        internal bool FailQueueTimerDispose { get; set; }
        internal int TimerDisposeAttempts { get; private set; }
        internal InvalidOperationException TimerDisposeFailure { get; } = new("queue timer disposal failure");
        internal int ActiveTimers => _clock.ActiveTimerCount;
        internal long EarliestTimerTimestamp => _clock.EarliestTimerTimestamp;
        internal void FailNextRateArm(bool create) => Volatile.Write(ref _rateArmFault, create ? 1 : 2);
        internal void FailNextArm() => Volatile.Write(ref _failNextArm, 1);
        internal Action? BeforeTimestampRead { get; set; }
        public override long TimestampFrequency => _clock.TimestampFrequency;
        internal int ClockFailuresRemaining => Volatile.Read(ref _clockFailuresRemaining);
        internal void FailNextTwoClockReads() => Volatile.Write(ref _clockFailuresRemaining, 2);
        internal void Advance(TimeSpan amount) => _clock.Advance(amount);
        public override long GetTimestamp()
        {
            BeforeTimestampRead?.Invoke();
            while (true)
            {
                var remaining = ClockFailuresRemaining;
                if (remaining == 0)
                    return unchecked(timestampOrigin + _clock.GetTimestamp());
                if (Interlocked.CompareExchange(ref _clockFailuresRemaining, remaining - 1, remaining) == remaining)
                    throw remaining == 2 ? InitializationFailure : CleanupFailure;
            }
        }
        public override DateTimeOffset GetUtcNow() => _clock.GetUtcNow();
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (Interlocked.Exchange(ref _failNextArm, 0) != 0)
                throw Failure;
            if (FailQueueTimerDispose && dueTime != Timeout.InfiniteTimeSpan)
                return new FaultingQueueTimer(this, _clock.CreateTimer(callback, state, dueTime, period));
            if (!wrapRateTimers || dueTime != Timeout.InfiniteTimeSpan)
                return _clock.CreateTimer(callback, state, dueTime, period);
            if (Interlocked.CompareExchange(ref _rateArmFault, 0, 1) == 1)
                throw RateArmFailure;
            return new FaultingRateTimer(this, _clock.CreateTimer(callback, state, dueTime, period));
        }

        private sealed class FaultingQueueTimer(FailingTimerProvider owner, ITimer timer) : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => timer.Change(dueTime, period);
            public void Dispose()
            {
                timer.Dispose();
                owner.TimerDisposeAttempts++;
                throw owner.TimerDisposeFailure;
            }
            public ValueTask DisposeAsync() => timer.DisposeAsync();
        }

        private sealed class FaultingRateTimer(FailingTimerProvider owner, ITimer timer) : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                if (dueTime != Timeout.InfiniteTimeSpan &&
                    Interlocked.CompareExchange(ref owner._rateArmFault, 0, 2) == 2)
                    throw owner.RateArmFailure;
                return timer.Change(dueTime, period);
            }

            public void Dispose() => timer.Dispose();
            public ValueTask DisposeAsync() => timer.DisposeAsync();
        }
    }

    private static void Ensure(bool condition, string message)
    {
        if (!condition)
            throw new Exception(message);
    }
}
