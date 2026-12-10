using System.Threading;
using SharpLink.Server;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.UnitTests.Server;

public sealed class AdmissionDynamicRateTransitionCarryRegressionTests
{
    [Test]
    public async Task TokenBucketUpdateShouldPreserveCadenceThatElapsedWhileBucketWasFull()
    {
        var time = new ManualTimeProvider();
        await using var kernel = new AdmissionStateKernel(time);
        var source = CreateProgram(
            kernel,
            options => ConfigureTokenBucket(options, limit: 1, tokensPerPeriod: 1, periodSeconds: 10));

        time.Advance(TimeSpan.FromSeconds(9));
        var replacement = CommitUpdate(
            kernel,
            source,
            options => ConfigureTokenBucket(options, limit: 2, tokensPerPeriod: 1, periodSeconds: 10));
        await ConsumeAsync(replacement, 2);

        time.Advance(TimeSpan.FromSeconds(1).Subtract(TimeSpan.FromTicks(1)));
        await EnsureRateRejectedAsync(replacement,
            "same-cadence update must not replenish before the original ten-second cadence boundary");
        time.Advance(TimeSpan.FromTicks(1));
        await ConsumeAsync(replacement, 1);
        await VerifyWaiterOwnershipAcrossRateViewsAsync(tokenBucket: true);
    }

    [Test]
    [Arguments(CarriedBarrierTarget.TokenBucket)]
    [Arguments(CarriedBarrierTarget.FixedWindow)]
    public async Task SameAlgorithmUpdateAfterFixedBoundaryShouldPreserveTargetOwnedConsumption(
        CarriedBarrierTarget targetKind)
    {
        var time = new ManualTimeProvider();
        await using var kernel = new AdmissionStateKernel(time);
        var source = CreateProgram(kernel, options => ConfigureLongSource(options, targetKind));
        await ConsumeAsync(source, 1);

        var replacement = CommitUpdate(
            kernel,
            source,
            options => ConfigureFastTarget(options, targetKind, limit: 1));
        await ConsumeAsync(replacement, 1);
        await EnsureRateRejectedAsync(replacement,
            $"{targetKind}: algorithm identity change through FixedWindow starts a fresh one-permit target generation");

        var resizedTarget = CommitUpdate(
            kernel,
            replacement,
            options => ConfigureFastTarget(options, targetKind, limit: 2));
        await ConsumeAsync(resizedTarget, 1);
        await EnsureRateRejectedAsync(resizedTarget,
            $"{targetKind}: same-algorithm resize must preserve the target generation's consumed permit instead of exposing a fresh two");
    }

    [Test]
    public async Task SlidingWindowLimitOnlyUpdateShouldPreserveIndividualSegmentAging()
    {
        var time = new ManualTimeProvider();
        await using var kernel = new AdmissionStateKernel(time);
        var source = CreateProgram(
            kernel,
            options => ConfigureSlidingWindow(options, limit: 2, windowSeconds: 4, segments: 4));

        await ConsumeAsync(source, 1);
        time.Advance(TimeSpan.FromSeconds(1));
        await ConsumeAsync(source, 1);
        time.Advance(TimeSpan.FromMilliseconds(500));

        var replacement = CommitUpdate(
            kernel,
            source,
            options => ConfigureSlidingWindow(options, limit: 3, windowSeconds: 4, segments: 4));
        await ConsumeAsync(replacement, 1);
        await EnsureRateRejectedAsync(replacement,
            "limit-only sliding update may expose exactly the new capacity while preserving old segment history");

        time.Advance(TimeSpan.FromSeconds(2.5));
        await ConsumeAsync(replacement, 1);
        await VerifyWaiterOwnershipAcrossRateViewsAsync(tokenBucket: false);
    }

    [Test]
    public async Task SlidingWindowSegmentRoundingMustNotExpireQuotaBeforeConfiguredWindow()
    {
        var time = new ManualTimeProvider();
        await using var kernel = new AdmissionStateKernel(time);
        var program = CreateProgram(
            kernel,
            options => ConfigureSlidingWindow(options, limit: 1, windowSeconds: 1, segments: 3));

        await ConsumeAsync(program, 1);
        time.Advance(TimeSpan.FromSeconds(1).Subtract(TimeSpan.FromTicks(1)));
        await EnsureRateRejectedAsync(program,
            "segment rounding must never make a one-second sliding-window permit expire one tick early");
    }

    private static async Task VerifyWaiterOwnershipAcrossRateViewsAsync(bool tokenBucket)
    {
        var time = new ManualTimeProvider();
        var window = TimeSpan.FromSeconds(10);
        var rule = new SharpLinkAdmissionRuleOptions();
        if (tokenBucket)
        {
            rule.UseTokenBucket(rate =>
            {
                rate.TokenLimit = 1;
                rate.TokensPerPeriod = 1;
                rate.ReplenishmentPeriod = window;
            });
        }
        else
        {
            rule.UseSlidingWindow(rate =>
            {
                rate.PermitLimit = 1;
                rate.Window = window;
                rate.SegmentsPerWindow = 2;
            });
        }

        using var source = AdmissionRateState.Create(rule, time);
        using (var initial = source.AttemptAcquire(1))
            Ensure(initial.IsAcquired, "exhaust the original rate policy");

        using var previousCaller = new CancellationTokenSource();
        var previous = source.AcquireAsyncForAdmission(previousCaller.Token);
        Ensure(!previous.IsCompleted && source.WaitingCount == 1, "the old caller must really queue");
        time.Advance(window);
        Ensure(previous.IsCompletedSuccessfully && source.RetainedLegacyWaitersForTests == 0,
            "the grant must not enter the cache before consumption");
        using (var result = await previous)
            Ensure(result.IsAcquired, "the first caller gets the original rate grant");
        Ensure(source.RetainedLegacyWaitersForTests == 1, "retain a complete and fenced node");

        using var caller = new CancellationTokenSource();
        var sourcePending = source.AcquireAsyncForAdmission(caller.Token);
        var raw = source.AcquireAsync(1);
        Ensure(ReferenceEquals(raw.AsTask(), raw.AsTask()),
            "ordinary RateLimiter must keep its independent Task-backed contract");
        Ensure(source.RetainedLegacyWaitersForTests == 0 && source.WaitingCount == 2,
            "the second admission wait reuses the node and shares FIFO with the original entry");

        using var successor = AdmissionRateState.Create(rule, time, source);
        source.CommitTransitionTo(successor);
        var next = successor.AcquireAsyncForAdmission(CancellationToken.None);
        Ensure(!next.IsCompleted && successor.WaitingCount == 1 && successor.RetainedLegacyWaitersForTests == 0,
            "the successor has its own queue and no inherited cache");
        previousCaller.Cancel();
        Ensure(!sourcePending.IsCompleted && !next.IsCompleted &&
            source.WaitingCount == 2 && successor.WaitingCount == 1,
            "the first caller's old registration must not touch either live waiter");

        time.Advance(window);
        Ensure(sourcePending.IsCompletedSuccessfully && !raw.IsCompleted && !next.IsCompleted &&
            successor.TransitionDebtForDiagnostics == 1,
            "the old grant stays first in its FIFO and still charges the successor's actual debt");
        source.Dispose();
        using (var rejected = await raw)
            Ensure(!rejected.IsAcquired, "retiring the old policy rejects its own still-linked Task waiter");
        using (var granted = await sourcePending)
            Ensure(granted.IsAcquired && source.RetainedLegacyWaitersForTests == 0,
                "late consumption still gets the old grant but cannot refill a retired cache");
        Ensure(successor.WaitingCount == 1, "retirement must not detach the successor's wait");

        time.Advance(window);
        using (var granted = await next)
            Ensure(granted.IsAcquired && successor.RetainedLegacyWaitersForTests == 1,
                "the successor delivers its own next grant and only then caches its own node");
        using var canceledCaller = new CancellationTokenSource();
        var canceled = successor.AcquireAsyncForAdmission(canceledCaller.Token);
        canceledCaller.Cancel();
        try
        {
            using var unexpected = await canceled;
            throw new InvalidOperationException("a canceled legacy waiter must not be granted");
        }
        catch (OperationCanceledException error) when (error.CancellationToken == canceledCaller.Token) { }
        Ensure(successor.WaitingCount == 0 && successor.RetainedLegacyWaitersForTests == 0,
            "a canceled delivery preserves its token without entering the pool");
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

    private static AdmissionProgram CommitUpdate(
        AdmissionStateKernel kernel,
        AdmissionProgram source,
        Action<SharpLinkAdmissionControlOptions> configure)
    {
        var options = new SharpLinkAdmissionControlOptions();
        configure(options);
        options.Validate();
        var replacement = kernel.CreateUpdateProgram(source, options, [], out var plan);
        plan.Commit();
        source.Retire();
        return replacement;
    }

    private static void ConfigureLongSource(
        SharpLinkAdmissionControlOptions options,
        CarriedBarrierTarget targetKind)
    {
        if (targetKind == CarriedBarrierTarget.TokenBucket)
        {
            options.Global.UseFixedWindow(rate =>
            {
                rate.PermitLimit = 1;
                rate.Window = TimeSpan.FromSeconds(40);
            });
            return;
        }

        ConfigureTokenBucket(options, limit: 1, tokensPerPeriod: 1, periodSeconds: 40);
    }

    private static void ConfigureFastTarget(
        SharpLinkAdmissionControlOptions options,
        CarriedBarrierTarget targetKind,
        int limit)
    {
        if (targetKind == CarriedBarrierTarget.TokenBucket)
        {
            ConfigureTokenBucket(options, limit, tokensPerPeriod: 1, periodSeconds: 1);
            return;
        }

        options.Global.UseFixedWindow(rate =>
        {
            rate.PermitLimit = limit;
            rate.Window = TimeSpan.FromSeconds(1);
        });
    }

    private static void ConfigureTokenBucket(
        SharpLinkAdmissionControlOptions options,
        int limit,
        int tokensPerPeriod,
        int periodSeconds)
        => options.Global.UseTokenBucket(rate =>
        {
            rate.TokenLimit = limit;
            rate.TokensPerPeriod = tokensPerPeriod;
            rate.ReplenishmentPeriod = TimeSpan.FromSeconds(periodSeconds);
        });

    private static void ConfigureSlidingWindow(
        SharpLinkAdmissionControlOptions options,
        int limit,
        int windowSeconds,
        int segments)
        => options.Global.UseSlidingWindow(rate =>
        {
            rate.PermitLimit = limit;
            rate.Window = TimeSpan.FromSeconds(windowSeconds);
            rate.SegmentsPerWindow = segments;
        });

    private static async Task ConsumeAsync(AdmissionProgram program, int count)
    {
        for (var index = 0; index < count; index++)
        {
            var decision = await program.Controller.AcquireAsync(
                CreateContext(), 1, allowQueue: false, CancellationToken.None);
            Ensure(decision.IsAcquired, $"expected permit {index + 1} of {count} to be available");
            decision.Lease!.Dispose();
        }
    }

    private static async Task EnsureRateRejectedAsync(AdmissionProgram program, string scenario)
    {
        var decision = await program.Controller.AcquireAsync(
            CreateContext(), 1, allowQueue: false, CancellationToken.None);
        decision.Lease?.Dispose();
        Ensure(!decision.IsAcquired && decision.Reason == "rate", scenario);
    }

    private static SharpLinkAdmissionContext CreateContext()
        => new(101, 202, RpcMethodKind.Unary, "dynamic-rate-transition-carry", null, null);

    private static void Ensure(bool condition, string scenario)
    {
        if (!condition)
            throw new Exception($"assert failed: {scenario}");
    }

    public enum CarriedBarrierTarget
    {
        TokenBucket,
        FixedWindow
    }
}
