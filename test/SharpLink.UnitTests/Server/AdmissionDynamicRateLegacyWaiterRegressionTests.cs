using System.Threading;
using System.Threading.RateLimiting;
using SharpLink.Server;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.UnitTests.Server;

public sealed class AdmissionDynamicRateLegacyWaiterRegressionTests
{
    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task RateTimerShouldNotRetainTheFirstWaitingCall(bool fixedWindow, bool alreadySuppressed)
    {
        var options = new SharpLinkAdmissionControlOptions();
        if (fixedWindow)
            ConfigureFixedWindowQueue(options);
        else
            ConfigureFastTokenBucketQueue(options);
        var clock = new RateFaultClock();
        using var limiter = AdmissionRateState.Create(options.Global, clock);
        using var first = limiter.AttemptAcquire(1);
        Ensure(first.IsAcquired, "first permit should be available");
        var context = new AsyncLocal<object?>();
        var marker = new object();
        context.Value = marker;
        var original = ExecutionContext.IsFlowSuppressed();
        try
        {
            ValueTask<RateLimitLease> pending;
            if (alreadySuppressed && !original)
            {
                using var flow = ExecutionContext.SuppressFlow();
                pending = limiter.AcquireAsync(1);
                Ensure(ExecutionContext.IsFlowSuppressed(), "timer creation restored its caller's suppressed flow");
            }
            else
            {
                pending = limiter.AcquireAsync(1);
            }

            Ensure(!pending.IsCompleted && clock.Created == 1, "the second call should arm one shared rate timer");
            Ensure(!clock.TimerCapturedContext, "the limiter's timer captured the first queued request");
            Ensure(ExecutionContext.IsFlowSuppressed() == original && ReferenceEquals(context.Value, marker),
                "suppressing timer flow changed the caller's execution context");
            var completion = AwaitPermit();
            context.Value = null;
            clock.Advance(TimeSpan.FromSeconds(40));
            await completion.WaitAsync(TimeSpan.FromSeconds(5));

            async Task AwaitPermit()
            {
                using var permit = await pending;
                Ensure(permit.IsAcquired && ReferenceEquals(context.Value, marker),
                    "the continuation must still have the caller's execution context");
            }
        }
        finally
        {
            context.Value = null;
        }
    }

    [Test]
    public async Task OldFixedWindowWaiterShouldDrainIndependentlyOfFreshTokenBucketTarget()
    {
        var time = new ManualTimeProvider();
        await using var kernel = new AdmissionStateKernel(time);
        var source = CreateProgram(kernel, options => ConfigureFixedWindowQueue(options));
        Ensure(source.TryAcquireUse(), "test must retain the old program while its waiter survives publication");

        try
        {
            var consumed = await source.Controller.AcquireAsync(
                CreateContext(), 1, allowQueue: true, CancellationToken.None);
            Ensure(consumed.IsAcquired, "source fixed window must grant its first permit");
            consumed.Lease!.Dispose();

            var oldQueued = source.Controller.AcquireAsync(
                CreateContext(), 1, allowQueue: true, CancellationToken.None).AsTask();
            Ensure(kernel.QueuedCalls == 1 && source.Controller.GlobalRateStateForTests!.WaitingCount == 1,
                "old request must own exactly one kernel queue reservation and one source rate waiter");

            var replacement = CreateUpdate(
                kernel,
                source,
                options => ConfigureFastTokenBucketQueue(options),
                out var plan);
            plan.Commit();
            source.Retire();

            await ConsumeAsync(replacement);
            await EnsureRateRejectedAsync(replacement,
                "the fresh TokenBucket generation must enforce its own one-token budget immediately");

            time.Advance(TimeSpan.FromSeconds(40));
            var oldDecision = await oldQueued;
            Ensure(oldDecision.IsAcquired,
                "old fixed-window waiter must remain valid and grant when its captured source window rolls");
            oldDecision.Lease!.Dispose();
            Ensure(kernel.QueuedCalls == 0 && source.Controller.GlobalRateStateForTests!.WaitingCount == 0,
                "old waiter completion must release its outer queue reservation exactly once");

            await ConsumeAsync(replacement);
            await EnsureRateRejectedAsync(replacement,
                "an old FixedWindow late grant must not be translated into debt on the independent TokenBucket generation");
        }
        finally
        {
            if (source.ActiveUses != 0)
                source.ReleaseUse();
        }

        Ensure(source.IsReclaimed && kernel.RateStateCount == 1,
            "retired source state must reclaim after the retained old-generation use ends");
        await VerifyTimerFaultsAfterDetachAsync();
        await VerifySuccessorRearmFaultAfterGrantAsync();
        await VerifyPublishRearmFaultAfterGrantAsync();
    }

    private static async Task VerifyTimerFaultsAfterDetachAsync()
    {
        var window = TimeSpan.FromSeconds(10);
        Action<SharpLinkAdmissionRuleOptions>[] policies =
        [
            rule => rule.UseFixedWindow(rate => { rate.PermitLimit = 1; rate.Window = window; }),
            rule => rule.UseTokenBucket(rate =>
            {
                rate.TokenLimit = 1;
                rate.TokensPerPeriod = 1;
                rate.ReplenishmentPeriod = window;
            }),
            rule => rule.UseSlidingWindow(rate =>
            {
                rate.PermitLimit = 1;
                rate.Window = window;
                rate.SegmentsPerWindow = 2;
            })
        ];

        foreach (var configure in policies)
            foreach (var phase in new[] { "cancel", "grant", "dispose" })
            {
                var clock = new RateFaultClock();
                var rule = new SharpLinkAdmissionRuleOptions();
                configure(rule);
                using var limiter = AdmissionRateState.Create(rule, clock);
                using (var initial = limiter.AttemptAcquire(1))
                    Ensure(initial.IsAcquired, "the original window must be exhausted");
                using var caller = new CancellationTokenSource();
                var waiter = limiter.AcquireAsync(1, caller.Token);
                Ensure(!waiter.IsCompleted && limiter.WaitingCount == 1, "the rate waiter must really be linked");

                clock.FailNext = phase == "dispose" ? TimerFault.Dispose : TimerFault.Change;
                Action trigger = phase switch
                {
                    "cancel" => caller.Cancel,
                    "grant" => () => clock.Advance(window),
                    _ => limiter.Dispose
                };
                VerifyOriginalTimerFault(clock, trigger);
                Ensure(limiter.WaitingCount == 0 && waiter.IsCompleted,
                    $"the {phase} receipt must complete even if timer cleanup failed after detachment");

                if (phase == "cancel")
                {
                    try
                    {
                        using var unexpected = await waiter;
                        throw new InvalidOperationException("a canceled waiter must throw");
                    }
                    catch (OperationCanceledException error) when (error.CancellationToken == caller.Token) { }
                }
                else
                {
                    using var result = await waiter;
                    Ensure(result.IsAcquired == (phase == "grant"), "keep the outcome selected before the timer fault");
                }
            }
    }

    private static async Task VerifySuccessorRearmFaultAfterGrantAsync()
    {
        var clock = new RateFaultClock();
        var window = TimeSpan.FromSeconds(10);
        var rule = new SharpLinkAdmissionRuleOptions();
        rule.UseTokenBucket(rate =>
        {
            rate.TokenLimit = 1;
            rate.TokensPerPeriod = 1;
            rate.ReplenishmentPeriod = window;
        });
        using var old = AdmissionRateState.Create(rule, clock);
        using (var initial = old.AttemptAcquire(1))
            Ensure(initial.IsAcquired, "consume quota in the real source generation");
        var oldest = old.AcquireAsync(1);
        using var successor = AdmissionRateState.Create(rule, clock, old);
        old.CommitTransitionTo(successor);
        var newer = successor.AcquireAsync(1);
        Ensure(old.WaitingCount == 1 && successor.WaitingCount == 1 && clock.Created == 2,
            "old and new waits must be owned by different timers in one rate lineage");

        clock.FailTimer = 2;
        clock.FailNext = TimerFault.Change;
        VerifyOriginalTimerFault(clock, () => clock.Advance(window));
        Ensure(old.WaitingCount == 0 && oldest.IsCompletedSuccessfully && successor.WaitingCount == 1 &&
            !newer.IsCompleted && successor.TransitionDebtForDiagnostics == 1,
            "the successor rearm fault must retain the propagated debt and publish only the already charged old grant");
        using (var granted = await oldest)
            Ensure(granted.IsAcquired, "retain the charge and publish the original grant");

        clock.Advance(TimeSpan.Zero);
        Ensure(!newer.IsCompleted, "the old grant's propagated debt must still block the successor in this window");
        clock.Advance(window);
        using var next = await newer.AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Ensure(next.IsAcquired && successor.WaitingCount == 0, "the healthy successor timer can admit the preserved waiter");
    }

    private static async Task VerifyPublishRearmFaultAfterGrantAsync()
    {
        var clock = new RateFaultClock();
        var sourceRule = new SharpLinkAdmissionRuleOptions();
        sourceRule.UseFixedWindow(rate => rate.PermitLimit = 1);
        using var source = AdmissionRateState.Create(sourceRule, clock);
        using (var first = source.AttemptAcquire(1))
            Ensure(first.IsAcquired, "source counter starts full");
        var wait = source.AcquireAsync(1);

        var targetRule = new SharpLinkAdmissionRuleOptions();
        targetRule.UseFixedWindow(rate => rate.PermitLimit = 2);
        using var target = AdmissionRateState.Create(targetRule, clock, source);
        source.CommitTransitionTo(target);
        clock.FailNext = TimerFault.Change;
        VerifyOriginalTimerFault(clock, target.OnPublished);
        Ensure(wait.IsCompletedSuccessfully && source.WaitingCount == 0 &&
            target.FixedWindowForTests!.ConsumedForTests == 2,
            "the published larger FixedWindow limit must keep the grant it already charged before rearm failed");
        using var lease = await wait;
        Ensure(lease.IsAcquired, "the policy publication path must deliver the detached grant");
    }

    private static void VerifyOriginalTimerFault(RateFaultClock clock, Action trigger)
    {
        Exception? observed = null;
        try
        {
            trigger();
        }
        catch (Exception error)
        {
            observed = error is AggregateException callbacks && callbacks.Flatten().InnerExceptions is [var timerFault]
                ? timerFault
                : error;
        }
        Ensure(ReferenceEquals(observed, clock.Failure), "the original timer fault must be preserved");
    }

    private enum TimerFault
    {
        None,
        Change,
        Dispose
    }

    private sealed class RateFaultClock : TimeProvider
    {
        private readonly ManualTimeProvider _clock = new();
        internal Exception Failure { get; } = new InvalidOperationException("injected failure after rate waiter detachment");
        internal TimerFault FailNext;
        internal int FailTimer;
        internal int Created { get; private set; }
        internal bool TimerCapturedContext { get; private set; }
        public override DateTimeOffset GetUtcNow() => _clock.GetUtcNow();
        public override long TimestampFrequency => _clock.TimestampFrequency;
        public override long GetTimestamp() => _clock.GetTimestamp();
        internal void Advance(TimeSpan amount) => _clock.Advance(amount);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            TimerCapturedContext |= ExecutionContext.Capture() is not null;
            return new FaultTimer(this, ++Created, _clock.CreateTimer(callback, state, dueTime, period));
        }

        private void ThrowIfSelected(int id, TimerFault failure)
        {
            if (FailNext != failure || (FailTimer != 0 && FailTimer != id))
                return;
            FailNext = TimerFault.None;
            throw Failure;
        }

        private sealed class FaultTimer(RateFaultClock clock, int id, ITimer inner) : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                clock.ThrowIfSelected(id, TimerFault.Change);
                return inner.Change(dueTime, period);
            }

            public void Dispose()
            {
                inner.Dispose();
                clock.ThrowIfSelected(id, TimerFault.Dispose);
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    private static AdmissionProgram CreateProgram(
        AdmissionStateKernel kernel,
        Action<SharpLinkAdmissionControlOptions> configure)
    {
        var options = new SharpLinkAdmissionControlOptions();
        configure(options);
        options.Validate();
        return kernel.CreateProgram(options, []);
    }

    private static AdmissionProgram CreateUpdate(
        AdmissionStateKernel kernel,
        AdmissionProgram source,
        Action<SharpLinkAdmissionControlOptions> configure,
        out AdmissionUpdatePlan plan)
    {
        var options = new SharpLinkAdmissionControlOptions();
        configure(options);
        options.Validate();
        return kernel.CreateUpdateProgram(source, options, [], out plan);
    }

    private static void ConfigureFixedWindowQueue(SharpLinkAdmissionControlOptions options)
    {
        ConfigureQueue(options);
        options.Global.UseFixedWindow(rate =>
        {
            rate.PermitLimit = 1;
            rate.Window = TimeSpan.FromSeconds(40);
        });
    }

    private static void ConfigureFastTokenBucketQueue(SharpLinkAdmissionControlOptions options)
    {
        ConfigureQueue(options);
        options.Global.UseTokenBucket(rate =>
        {
            rate.TokenLimit = 1;
            rate.TokensPerPeriod = 1;
            rate.ReplenishmentPeriod = TimeSpan.FromSeconds(1);
        });
    }

    private static void ConfigureQueue(SharpLinkAdmissionControlOptions options)
    {
        options.MaxQueuedCalls = 1;
        options.MaxQueuedBytes = 1024;
        options.MaxQueueDelay = TimeSpan.FromMinutes(2);
    }

    private static async Task EnsureRateRejectedAsync(AdmissionProgram program, string scenario)
    {
        var decision = await program.Controller.AcquireAsync(
            CreateContext(), 1, allowQueue: false, CancellationToken.None);
        decision.Lease?.Dispose();
        Ensure(!decision.IsAcquired && decision.Reason == "rate", scenario);
    }

    private static async Task ConsumeAsync(AdmissionProgram program)
    {
        var decision = await program.Controller.AcquireAsync(
            CreateContext(), 1, allowQueue: false, CancellationToken.None);
        Ensure(decision.IsAcquired, "expected target rate permit to become available");
        decision.Lease!.Dispose();
    }

    private static SharpLinkAdmissionContext CreateContext()
        => new(101, 202, RpcMethodKind.Unary, "dynamic-rate-legacy-waiter", null, null);

    private static void Ensure(bool condition, string scenario)
    {
        if (!condition)
            throw new Exception($"assert failed: {scenario}");
    }
}
