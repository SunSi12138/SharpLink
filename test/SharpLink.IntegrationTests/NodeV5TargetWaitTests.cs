using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    public async Task TargetWaitStatisticsIncludeTimeoutAndCancellationAcrossRevisions()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var clock = new ManualTimeProvider();
        var pipe = "n5-ready-stats-" + Guid.NewGuid().ToString("N");
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api").Build();
        await using var client = SharpLinkNode.CreateBuilder().ConfigureRuntime(b => b.UseTimeProvider(clock))
            .DialPipe("dial", pipe).AllowAnonymous("dial").Build();
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        await using var target = await client.CreateTargetAsync("stats", new([]), ct);
        var waiting = target.WaitForReadyAsync(TimeSpan.FromSeconds(2), ct);
        CheckWaits(0, 0);
        clock.Advance(TimeSpan.FromSeconds(2));
        await ExpectAsync<TimeoutException>(() => waiting.WaitAsync(ct), _ => true);
        CheckWaits(1, 2);

        using var caller = new CancellationTokenSource();
        waiting = target.WaitForReadyAsync(TimeSpan.FromSeconds(10), caller.Token);
        clock.Advance(TimeSpan.FromSeconds(3));
        CheckWaits(1, 2);
        caller.Cancel();
        await ExpectAsync<OperationCanceledException>(() => waiting.WaitAsync(ct), e => e.CancellationToken == caller.Token);
        CheckWaits(2, 5);

        waiting = target.WaitForReadyAsync(TimeSpan.FromSeconds(10), ct);
        clock.Advance(TimeSpan.FromSeconds(4));
        CheckWaits(2, 5);
        var change = await target.ReplaceAsync(new(["dial"]), Timeout.InfiniteTimeSpan, cancellationToken: ct);
        await waiting.WaitAsync(ct);
        Check(target.Status.IsReady && change.Revision == 2, "A waiting caller did not follow the new target revision.");
        CheckWaits(3, 9);

        var removal = await target.RemoveAsync(cancellationToken: ct);
        await removal.Retirement.WhenReleased.WaitAsync(ct);
        await using var replacement = await client.CreateTargetAsync("stats", new([]), ct);
        Check(replacement.RegistrationId != target.RegistrationId &&
            replacement.Statistics is { ReadyWaits: 0, ReadyWaitDuration.Ticks: 0 },
            "The new registration inherited the previous target's wait statistics.");
        CheckWaits(3, 9);

        void CheckWaits(int count, int seconds)
        {
            var statistics = target.Statistics;
            Check(statistics.ReadyWaits == count && statistics.ReadyWaitDuration == TimeSpan.FromSeconds(seconds),
                $"Expected {count} completed waits totaling {seconds} s, observed {statistics}.");
        }
    }
}
