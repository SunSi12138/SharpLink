using System.IO.Pipelines;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task EligibilitySnapshotConsumesTheOriginalPreparationBudget(bool explicitPreparation)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var clock = new ManualTimeProvider();
        var budget = TimeSpan.FromMilliseconds(100);
        var requests = new Pipe();
        var replies = new Pipe();
        await using var remote = new DrainPipe(replies, requests);
        await using var node = SharpLinkNode.CreateBuilder().UseLimits(new() { CallTimeout = budget })
            .ConfigureRuntime(builder => builder.UseTimeProvider(clock))
            .Dial("wire", () => new DrainPipeFactory(new DrainPipe(requests, replies)))
            .AllowAnonymous("wire").Build();
        var wire = new WirePeer(remote, ct);
        await using var peer = await OpenBudgetPeerAsync(node, wire, ct);
        var contract = node.ResolveContract(typeof(INodeV5Counter)).Contract;
        var snapshots = 0;
        var proxy = PeerChannel.Create<INodeV5Counter>(node, () =>
        {
            // On-demand calls first check for an already prepared route.
            if (++snapshots == (explicitPreparation ? 1 : 2)) clock.Advance(TimeSpan.FromMilliseconds(40));
            return [peer];
        }, null);
        Task waiting = explicitPreparation ? proxy.PrepareAsync(budget, ct).AsTask() : proxy.Service.Add(41, ct).AsTask();
        Check(clock.HasActiveTimerAt(budget.Ticks), "Selection restarted the binding timeout.");
        var follower = peer.CreateProxy<INodeV5Counter>().PrepareAsync(TimeSpan.FromSeconds(2), ct).AsTask();
        clock.Advance(TimeSpan.FromMilliseconds(59));
        Check(!waiting.IsCompleted, "The preparation budget expired early.");
        clock.Advance(TimeSpan.FromMilliseconds(1));
        await ExpectAsync<SharpLinkException>(() => waiting.WaitAsync(ct),
            error => error.Code == SharpLinkErrorCode.DeadlineExceeded);
        Check(!follower.IsCompleted && peer.IsActive, "Expiry cancelled the shared exchange.");
        await wire.GrantAsync(0, 1, contract, 0x1000001);
        await follower.WaitAsync(ct);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task RevalidationCannotPublishAfterTheObserverExpiresOrCancels(bool cancel)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var observer = new CancellationTokenSource();
        var ct = guard.Token;
        var clock = new ManualTimeProvider();
        var budget = TimeSpan.FromMilliseconds(100);
        var requests = new Pipe();
        var replies = new Pipe();
        await using var remote = new DrainPipe(replies, requests);
        await using var node = SharpLinkNode.CreateBuilder().ConfigureRuntime(builder => builder.UseTimeProvider(clock))
            .Dial("wire", () => new DrainPipeFactory(new DrainPipe(requests, replies)))
            .AllowAnonymous("wire").Build();
        var wire = new WirePeer(remote, ct);
        await using var peer = await OpenBudgetPeerAsync(node, wire, ct);
        var contract = node.ResolveContract(typeof(INodeV5Counter)).Contract;
        var snapshots = 0;
        var proxy = PeerChannel.Create<INodeV5Counter>(node, () =>
        {
            if (++snapshots == 2)
            {
                if (cancel) observer.Cancel();
                else clock.Advance(budget);
            }
            return [peer];
        }, new() { RequireExplicitPreparation = true });
        var waiting = proxy.PrepareAsync(budget, observer.Token).AsTask();
        await wire.GrantAsync(0, 1, contract, 0x1000001);
        if (cancel)
            await ExpectAsync<OperationCanceledException>(() => waiting.WaitAsync(ct),
                error => error.CancellationToken == observer.Token);
        else
            await ExpectAsync<SharpLinkException>(() => waiting.WaitAsync(ct),
                error => error.Code == SharpLinkErrorCode.DeadlineExceeded);
        await ExpectAsync<SharpLinkException>(() => proxy.Service.Add(41, ct).AsTask().WaitAsync(ct),
            error => error.Code == SharpLinkErrorCode.NotPrepared);
        await proxy.PrepareAsync(budget, ct).AsTask().WaitAsync(ct);
    }
}
