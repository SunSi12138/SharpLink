using SharpLink.Sdk;

namespace SharpLink.UnitTests.Runtime;

public sealed class CanaryPolicyTests
{
    [Test]
    public async Task StickyCohortGrowsMonotonicallyAcrossMethodsAndConnections()
    {
        var policy = new SharpLinkStickyGenerationRouter("tenant", 10);
        var second = new SharpLinkStickyGenerationRouter("tenant", 10);
        var selected = 0;
        var expanded = 0;
        var stable = true;
        for (var i = 0; i < 1_000; i++)
        {
            var request = Request("客户-" + i);
            policy.CanaryWeightPercent = 10;
            var initial = policy.UseCanary(request);
            if (initial)
                selected++;
            stable &= second.UseCanary(request with { MethodId = 22, CanaryPublication = 99 }) == initial;
            policy.CanaryWeightPercent = 50;
            if (policy.UseCanary(request))
                expanded++;
            else
                stable &= !initial;
        }
        await Assert.That(stable && selected > 0 && expanded > selected && expanded < 1_000).IsTrue();
        var exact = new SharpLinkStickyGenerationRouter("tenant", requiredValue: "internal");
        await Assert.That(exact.UseCanary(Request("internal"))).IsTrue();
        await Assert.That(exact.UseCanary(Request("Internal"))).IsFalse();
        await Assert.That(exact.UseCanary(Request("internal", "internal"))).IsFalse();
        await Assert.That(exact.UseCanary(Request(""))).IsFalse();
        await Assert.That(exact.UseCanary(default)).IsFalse();
        exact.RollbackToPrimary();
        await Assert.That(exact.UseCanary(Request("internal"))).IsFalse();

        static SharpLinkGenerationContext Request(string value, string? duplicate = null)
        {
            var entry = new KeyValuePair<string, string>("tenant", value);
            return new(1, 2, duplicate is null ? new SharpLinkMetadata(entry) :
                new SharpLinkMetadata(entry, new("tenant", duplicate)), 3, 4);
        }
    }

    [Test]
    public async Task TerminalWinnersAreIsolatedByWindowAndRespectCancellation()
    {
        var policy = new SharpLinkHealthGenerationRouter(new SharpLinkWeightedGenerationRouter(100),
            sampleSize: 2, failurePercent: 50);
        var sampler = new CanarySampler(policy);
        var observation = new SharpLinkInvocationObservation();
        var old = sampler.Start(1, observation);
        await Assert.That(ReferenceEquals(observation, old.Response)).IsTrue();
        policy.Reset();
        old.Finish(PendingCallCompletionReason.RemoteError, null);
        var cancelled = sampler.Start(1, null);
        await Assert.That(cancelled.Response).IsNull();
        cancelled.Finish(PendingCallCompletionReason.UserCancellation, new OperationCanceledException());
        sampler.Start(1, null).Finish(PendingCallCompletionReason.ConsumerAbandoned, new OperationCanceledException());
        sampler.Start(1, null).Finish(PendingCallCompletionReason.RemoteStreamComplete, null);
        await Assert.That(policy.UseCanary(default)).IsTrue();
        sampler.Start(1, null).Finish(PendingCallCompletionReason.DeadlineExceeded, new TimeoutException());
        await Assert.That(policy.UseCanary(default)).IsFalse();
        policy.Reset();
        var late = sampler.Start(2, null);
        policy.RollbackToPrimary();
        late.Finish(PendingCallCompletionReason.Response, null);
        await Assert.That(policy.IsRolledBack).IsTrue();
    }

    [Test]
    public async Task OnlyTheWinningTerminalReasonDeterminesStreamHealth()
    {
        var policy = new SharpLinkHealthGenerationRouter(new SharpLinkWeightedGenerationRouter(100),
            sampleSize: 3, failurePercent: 33);
        var sampler = new CanarySampler(policy);
        sampler.Start(1, null).Finish(PendingCallCompletionReason.UserCancellation, new OperationCanceledException());
        sampler.Start(2, null).Finish(PendingCallCompletionReason.ConsumerAbandoned, new OperationCanceledException());
        sampler.Start(3, null).Finish(PendingCallCompletionReason.RemoteStreamComplete, null);
        sampler.Start(4, null).Finish(PendingCallCompletionReason.RemoteStreamComplete,
            new SharpLinkException(SharpLinkErrorCode.Internal, "remote error"));
        await Assert.That(policy.IsRolledBack).IsFalse();
        sampler.Start(5, null).Finish(PendingCallCompletionReason.RemoteStreamComplete, null);
        await Assert.That(policy.IsRolledBack).IsTrue();
    }

    [Test]
    public async Task HealthWindowClosesExactlyOnceAtConcurrentThreshold()
    {
        var policy = new SharpLinkHealthGenerationRouter(new SharpLinkWeightedGenerationRouter(100),
            sampleSize: 200, failurePercent: 10);
        var window = policy.CurrentWindow;
        Parallel.For(0, 199, i => window.Record(i < 20, default));
        await Assert.That(policy.IsRolledBack).IsFalse();
        window.Record(false, default);
        await Assert.That(policy.IsRolledBack).IsTrue();
        policy.Reset();
        window = policy.CurrentWindow;
        Parallel.For(0, 200, i => window.Record(i < 19, default));
        await Assert.That(policy.IsRolledBack).IsFalse();
        Parallel.For(0, 200, i => window.Record(i < 20, default));
        await Assert.That(policy.IsRolledBack).IsTrue();
    }
}
