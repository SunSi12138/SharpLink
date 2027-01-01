using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    public async Task TargetExpiryCancelsPublishedHandshakesWithoutClosingTheResolver()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var clock = new ManualTimeProvider();
        var pipe = "n5-expire-" + Guid.NewGuid().ToString("N");
        var dial = new FrozenTargetDialer();
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api").Build();
        await using var node = SharpLinkNode.CreateBuilder().ConfigureRuntime(b => b.UseTimeProvider(clock))
            .DialPipe("a", pipe).Dial("b", () => dial).AllowAnonymous("a", "b").Build();
        await Task.WhenAll(server.StartAsync(ct), node.StartAsync(ct));
        await using var target = await node.CreateTargetAsync("payments", new([]), ct);
        try
        {
            var resolution = new NodeTargetResolution(1, new(["a", "b"]), clock.GetUtcNow().AddSeconds(1));
            await target.RefreshAsync(_ => ValueTask.FromResult(resolution), Timeout.InfiniteTimeSpan, ct);
            await dial.Started.Task.WaitAsync(ct);
            var failure = new IOException("Resolver failed.");
            await ExpectAsync<IOException>(() => target.RefreshAsync(_ => ValueTask.FromException<NodeTargetResolution>(failure),
                Timeout.InfiniteTimeSpan, ct).AsTask(), error => ReferenceEquals(error, failure));
            Check(target.Status is { IsReady: true, Revision: 2 }, "A resolver error dropped an unexpired snapshot.");
            clock.Advance(TimeSpan.FromSeconds(1));
            Check(!target.Status.IsReady, "An expired snapshot remained routable.");
            await dial.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(3), ct);
            var receipt = await target.RefreshAsync(_ => ValueTask.FromResult(new NodeTargetResolution(2, new(["a"]))),
                Timeout.InfiniteTimeSpan, ct);
            Check(receipt != null && target.Status.IsReady && !receipt.Retirement.ReferencesReleased,
                "Expiry closed the registration or lost the still-running handshake.");
            dial.Return.TrySetResult();
            await receipt!.Retirement.WaitAsync(ct);
        }
        finally { dial.Return.TrySetResult(); }
    }

    [Test]
    public async Task TargetCancelledCandidateRetainsItsOnlySlotUntilPhysicalRelease()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var caller = new CancellationTokenSource();
        var ct = guard.Token;
        var pipe = "n5-candidate-" + Guid.NewGuid().ToString("N");
        var dial = new FrozenTargetDialer();
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api").Build();
        await using var node = SharpLinkNode.CreateBuilder().UseLimits(new() { MaxTargetSurgeSessions = 1 })
            .DialPipe("a", pipe).Dial("b", () => dial).AllowAnonymous("a", "b").Build();
        await Task.WhenAll(server.StartAsync(ct), node.StartAsync(ct));
        await using var target = await node.CreateTargetAsync("payments", new(["a"]), ct);
        await target.WaitForReadyAsync(Timeout.InfiniteTimeSpan, ct);
        try
        {
            var candidate = target.ReplaceAsync(new(["b"]), Timeout.InfiniteTimeSpan, cancellationToken: caller.Token).AsTask();
            await dial.Started.Task.WaitAsync(ct);
            await Refused();
            await caller.CancelAsync();
            await ExpectAsync<OperationCanceledException>(() => candidate.WaitAsync(ct), e => e.CancellationToken == caller.Token);
            await dial.Cancelled.Task.WaitAsync(ct);
            await Refused();
            Check(target.Statistics.ActiveDials == 1 && target.Status is { Revision: 1, IsReady: true },
                "Cancellation freed a dial slot before the transport returned.");
            var withdrawn = await target.ReplaceAsync(new([]), Timeout.InfiniteTimeSpan, cancellationToken: ct);
            Check(!withdrawn.Retirement.ReferencesReleased, "A cancelled candidate escaped its old revision.");
            dial.Return.TrySetResult();
            await withdrawn.Retirement.WaitAsync(ct);
            await target.ReplaceAsync(new(["a"]), Timeout.InfiniteTimeSpan, cancellationToken: ct);
            Check(target.Status is { Revision: 3, IsReady: true } && target.Statistics.ActiveDials == 0,
                "A returned dial kept its session slot.");
        }
        finally { dial.Return.TrySetResult(); }

        Task Refused() => ExpectAsync<SharpLinkException>(() => target.ReplaceAsync(new(["a"]),
            Timeout.InfiniteTimeSpan, cancellationToken: ct).AsTask(), e => e.Code == SharpLinkErrorCode.Unavailable);
    }

    [Test]
    public async Task TargetZeroSurgeWaitsForWithdrawalToFinishBeforeGrowingAnEmptyPool()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var pipe = "n5-withdraw-" + Guid.NewGuid().ToString("N");
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api").Build();
        await using var service = await server.CreateServiceAsync<INodeV5Counter>(new Counter(2), Expose.On("api"), ct);
        await using var node = SharpLinkNode.CreateBuilder().UseLimits(new() { MaxTargetSurgeSessions = 0 })
            .DialPipe("a", pipe).AllowAnonymous("a").Build();
        await Task.WhenAll(server.StartAsync(ct), node.StartAsync(ct));
        await using var target = await node.CreateTargetAsync("payments", new(["a"]), ct);
        await target.WaitForReadyAsync(Timeout.InfiniteTimeSpan, ct);
        await using var stream = target.GetProxy<INodeV5Counter>().Count(3, ct).GetAsyncEnumerator(ct);
        Check(await stream.MoveNextAsync() && stream.Current == 2, "The initial stream was not delivered.");
        var receipt = await target.ReplaceAsync(new([]), Timeout.InfiniteTimeSpan, cancellationToken: ct);
        var growth = new NodeTargetOptions(["a"]) { SessionsPerEndpoint = 2 };
        await ExpectAsync<SharpLinkException>(() => target.ReplaceAsync(growth, Timeout.InfiniteTimeSpan,
            cancellationToken: ct).AsTask(), e => e.Code == SharpLinkErrorCode.Unavailable);
        Check(!receipt.Retirement.ReferencesReleased && await stream.MoveNextAsync() && stream.Current == 3,
            "An empty snapshot bypassed the no-overlap limit or cut the old stream.");
        await stream.DisposeAsync();
        await receipt.Retirement.WaitAsync(ct);
        await target.ReplaceAsync(growth, Timeout.InfiniteTimeSpan, cancellationToken: ct);
        Check(target.Status.IsReady, "A fully drained target could not grow again.");
    }
}
