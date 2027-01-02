using System.IO.Pipelines;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    public async Task OneHundredPreparationsShareOneBindWhileAnotherGenerationWaitsForItsOwnGrant()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var requests = new Pipe();
        var replies = new Pipe();
        await using var remote = new DrainPipe(replies, requests);
        await using var node = SharpLinkNode.CreateBuilder()
            .Dial("wire", () => new DrainPipeFactory(new DrainPipe(requests, replies)))
            .Authenticate("wire", RolloutIdentity("east")).Build();
        var wire = new WirePeer(remote, ct);
        await using var peer = await OpenBudgetPeerAsync(node, wire, ct);
        var endpoint = node.Peers.GetEndpoint("peer", "east");
        var contract = node.ResolveContract(typeof(INodeV5Counter)).Contract;
        var generation = new RpcGenerationId(Guid.NewGuid(), Guid.NewGuid(), 7);
        var next = generation with { Generation = 8 };
        var strict = new RpcProxyOptions { RequireExplicitPreparation = true };
        var timeout = TimeSpan.FromSeconds(10);
        var proxies = Enumerable.Range(0, 100).Select(i => i % 2 == 0
            ? peer.CreateRoutedProxy<INodeV5Counter>(RpcGenerationSelection.Exact(generation), strict)
            : endpoint.CreateRoutedProxy<INodeV5Counter>(RpcGenerationSelection.Exact(generation), strict)).ToArray();
        var other = peer.CreateRoutedProxy<INodeV5Counter>(RpcGenerationSelection.Exact(next), strict);

        // Hold both acknowledgements until every observer is waiting on the same physical session.
        var waiting = proxies.Select(p => p.PrepareAsync(timeout, ct).AsTask()).ToArray();
        var separate = other.PrepareAsync(timeout, ct).AsTask();
        Check(waiting.All(t => !t.IsCompleted) && !separate.IsCompleted, "A proxy prepared before its grant.");
        await wire.GrantAsync(0, 1, contract, 0x1000001, Selector(generation));
        await Task.WhenAll(waiting).WaitAsync(ct);
        Check(!separate.IsCompleted, "The first generation's grant satisfied a different selector.");
        await wire.GrantAsync(0, 2, contract, 0x1000011, Selector(next));
        await separate.WaitAsync(ct);

        // A duplicate Bind would displace the second selector or the first business frame.
        // Check that every strict handle actually published its own selection.
        int offset = contract.Methods.TakeWhile(m => m.Name != nameof(INodeV5Counter.Add)).Count();
        int id = 0;
        foreach (var proxy in proxies.Append(other))
        {
            var call = proxy.Service.Add(++id, ct).AsTask();
            var request = await wire.ReadAsync(4, 0, id);
            request.Request((ReferenceEquals(proxy, other) ? 0x1000011 : 0x1000001) + offset);
            request.End(I32(id));
            await wire.WriteAsync(5, 0, id, [.. new byte[8], .. I32(id + 1)]);
            Check(await call.WaitAsync(ct) == id + 1, "The prepared proxy lost its reply.");
        }

        static byte[] Selector(RpcGenerationId target) => [0x47, 1, 1, .. target.PublisherEpoch.ToByteArray(),
            .. target.RegistrationId.ToByteArray(), .. I64(target.Generation)];
    }

    [Test]
    public async Task ProxyFactoriesRejectIncompatiblePreparationOptionsBeforeBinding()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var requests = new Pipe();
        var replies = new Pipe();
        await using var remote = new DrainPipe(replies, requests);
        await using var node = SharpLinkNode.CreateBuilder()
            .Dial("wire", () => new DrainPipeFactory(new DrainPipe(requests, replies)))
            .Authenticate("wire", RolloutIdentity("east")).Build();
        var wire = new WirePeer(remote, ct);
        await using var peer = await OpenBudgetPeerAsync(node, wire, ct);
        var endpoint = node.Peers.GetEndpoint("peer", "east");
        await Reject(() => peer.CreateProxy<INodeV5Counter>(new() { WaitForReconnect = true }));
        await Reject(() => peer.CreateProxy<INodeV5Counter>(new() { BalancePreparedEndpoints = true }));
        await Reject(() => peer.CreateProxy<INodeV5Counter>(new()
            { BalancePreparedEndpoints = true, AutoPrepareNewConnections = true }));
        await Reject(() => endpoint.CreateProxy<INodeV5Counter>(new() { AutoPrepareNewConnections = true }));
        await Reject(() => endpoint.CreateProxy<INodeV5Counter>(new()
            { RequireExplicitPreparation = true, WaitForReconnect = true }));

        // Default construction on either target also leaves the wire idle until first use.
        _ = peer.GetProxy<INodeV5Counter>();
        _ = endpoint.CreateProxy<INodeV5Counter>();
        await wire.WriteAsync(14, 1, 1, [7]);
        (await wire.ReadAsync(15, 1, 1)).End([7]);

        static Task Reject(Func<RpcProxy<INodeV5Counter>> create) =>
            ExpectAsync<ArgumentException>(() => Task.FromResult(create()), error => error.ParamName == "options");
    }
}
