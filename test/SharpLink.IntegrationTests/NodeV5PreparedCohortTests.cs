using System.IO.Pipelines;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    public async Task OneHundredIndependentPreparationsShareOneWireTransactionAcrossProxyKinds()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        using var observer = new CancellationTokenSource();
        var requests = new Pipe();
        var replies = new Pipe();
        await using var remote = new DrainPipe(replies, requests);
        await using var node = SharpLinkNode.CreateBuilder()
            .Dial("wire", () => new DrainPipeFactory(new DrainPipe(requests, replies)))
            .Authenticate("wire", RolloutIdentity("east")).Build();
        var wire = new WirePeer(remote, ct);
        await using var peer = await OpenBudgetPeerAsync(node, wire, ct);
        var contract = node.ResolveContract(typeof(INodeV5Counter)).Contract;
        var endpoint = node.Peers.GetEndpoint("peer", "east");
        var strict = new RpcProxyOptions { RequireExplicitPreparation = true };
        var handles = Enumerable.Range(0, 100).Select(i => i % 2 == 0
            ? peer.CreateProxy<INodeV5Counter>(strict) : endpoint.CreateProxy<INodeV5Counter>(strict)).ToArray();

        // Withhold the only acknowledgement until every handle has joined.
        var preparing = handles.Select((handle, i) => handle.PrepareAsync(TimeSpan.FromSeconds(10),
            i == 0 ? observer.Token : ct).AsTask()).ToArray();
        Check(preparing.All(t => !t.IsCompleted), "Preparation finished without a grant.");
        await observer.CancelAsync();
        await ExpectAsync<OperationCanceledException>(() => preparing[0].WaitAsync(ct),
            error => error.CancellationToken == observer.Token);
        Check(preparing.Skip(1).All(t => !t.IsCompleted), "Withdrawing the initiator terminated a follower.");
        await wire.GrantAsync(0, 1, contract, 0x1000001);
        await Task.WhenAll(preparing.Skip(1)).WaitAsync(ct);
        await ExpectAsync<SharpLinkException>(() => handles[0].Service.Add(41, ct).AsTask(),
            error => error.Code == SharpLinkErrorCode.NotPrepared);

        // An additional Bind would precede this request on the wire.
        var call = handles[^1].Service.Add(41, ct).AsTask();
        var request = await wire.ReadAsync(4, 0, 1);
        request.Request(0x1000001 + contract.Methods.TakeWhile(m => m.Name != nameof(INodeV5Counter.Add)).Count());
        request.End(I32(41));
        await wire.WriteAsync(5, 0, 1, [.. new byte[8], .. I32(42)]);
        Check(await call.WaitAsync(ct) == 42, "The shared grant was unusable.");
    }

    [Test]
    public async Task IdentityBalancesOnlyItsPreparedSessionsAcrossRejectionAndReconnect()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var timeout = TimeSpan.FromSeconds(5);
        var pipe = "n5-cohort-" + Guid.NewGuid().ToString("N");
        SharpLinkNode Server(string name) => SharpLinkNode.CreateBuilder().ListenPipe("api", pipe + name)
            .AllowAnonymous("api").Build();
        await using var a = Server("a");
        await using var b = Server("b");
        await using var c = Server("c");
        await using var one = await a.CreateServiceAsync<INodeV5Counter>(new Counter(1), Expose.On("api"), ct);
        await using var two = await b.CreateServiceAsync<INodeV5Counter>(new Counter(2), Expose.On("api"), ct);
        await using var three = await c.CreateServiceAsync<INodeV5Counter>(new Counter(3), Expose.On("api"), ct);
        var requests = new Pipe();
        var replies = new Pipe();
        await using var remote = new DrainPipe(replies, requests);
        var wire = new WirePeer(remote, ct);
        var east = RolloutIdentity("east", "read");
        await using var client = SharpLinkNode.CreateBuilder()
            .DialPipe("a", pipe + "a").Authenticate("a", east)
            .DialPipe("b", pipe + "b").Authenticate("b", east)
            .DialPipe("c", pipe + "c").Authenticate("c", east)
            .DialPipe("other", pipe + "a").Authenticate("other", RolloutIdentity("west", "read"))
            .Dial("wire", () => new DrainPipeFactory(new DrainPipe(requests, replies)))
            .Authenticate("wire", east).Build();
        await Task.WhenAll(a.StartAsync(ct), b.StartAsync(ct), c.StartAsync(ct), client.StartAsync(ct));
        var first = await client.OpenSessionAsync("a", ct);
        await using var rejected = await OpenDrainPeerAsync(client.OpenSessionAsync("wire", ct), wire, 3, ct);
        var third = await client.OpenSessionAsync("c", ct);
        var other = await client.OpenSessionAsync("other", ct);
        var pinned = first.CreateProxy<INodeV5Counter>();
        // Warm the two successes before preparing the identity. The snapshot
        // can then publish both immediately, even with the third Bind pending.
        await pinned.PrepareAsync(timeout, ct);
        await third.CreateProxy<INodeV5Counter>().PrepareAsync(timeout, ct);
        await other.CreateProxy<INodeV5Counter>().PrepareAsync(timeout, ct);
        var target = client.Peers.GetEndpoint("peer", "east", "read").CreateProxy<INodeV5Counter>(
            new() { BalancePreparedEndpoints = true, RequireExplicitPreparation = true });
        await target.PrepareAsync(timeout, ct);
        var contract = client.ResolveContract(typeof(INodeV5Counter)).Contract;
        (await wire.ReadAsync(2, 0, 1)).End(WireView(contract.ContractId, contract.Methods.ToArray()));
        var failed = rejected.CreateProxy<INodeV5Counter>().PrepareAsync(timeout, ct).AsTask();
        await wire.WriteAsync(3, 0, 1, [14, 0, 0, 0, 0, 0, 0, 0]);
        await ExpectAsync<SharpLinkException>(() => failed, error => error.Code == SharpLinkErrorCode.NotFound);
        await CheckRotation(1, 3);

        await rejected.DisposeAsync();
        var replacement = await client.OpenSessionAsync("b", ct);
        await replacement.CreateProxy<INodeV5Counter>().PrepareAsync(timeout, ct);
        await CheckRotation(1, 3);
        await first.DisposeAsync();
        await ExpectAsync<SharpLinkException>(() => pinned.Service.Add(0, ct).AsTask(),
            error => error.Code == SharpLinkErrorCode.Unavailable);
        await CheckRotation(3);

        await using var stream = target.Service.Count(2, ct).GetAsyncEnumerator(ct);
        Check(await stream.MoveNextAsync() && stream.Current == 3, "The stream opened on an unprepared session.");
        await target.PrepareAsync(timeout, ct);
        await CheckRotation(2, 3);
        Check(await stream.MoveNextAsync() && stream.Current == 4 && !await stream.MoveNextAsync(),
            "Preparing the replacement moved or terminated an existing stream.");

        async Task CheckRotation(params int[] expected)
        {
            var seen = new int[expected.Length * 3];
            for (var i = 0; i < seen.Length; ++i) seen[i] = await target.Service.Add(0, ct);
            Check(seen.Take(expected.Length).Order().SequenceEqual(expected) &&
                seen.Skip(expected.Length).SequenceEqual(seen.Take(seen.Length - expected.Length)),
                $"Unexpected prepared session rotation: {string.Join(",", seen)}.");
        }
    }

    [Test]
    public async Task StrictIdentityReportsNotPreparedWithoutMaskingSubmittedDelivery()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var requests = new Pipe();
        var replies = new Pipe();
        await using var remote = new DrainPipe(replies, requests);
        await using var node = SharpLinkNode.CreateBuilder().UseLimits(new() { MaxIdempotentAttempts = 2 })
            .Dial("wire", () => new DrainPipeFactory(new DrainPipe(requests, replies)))
            .Authenticate("wire", RolloutIdentity("east")).Build();
        var wire = new WirePeer(remote, ct);
        await using var peer = await OpenBudgetPeerAsync(node, wire, ct);
        var strict = new RpcProxyOptions { RequireExplicitPreparation = true };
        var other = node.Peers.GetEndpoint("peer", "west").CreateProxy<IObservedRead>(strict);
        await ExpectAsync<SharpLinkException>(() => other.Service.Load(ct).AsTask(),
            error => error.Code == SharpLinkErrorCode.NotPrepared);

        var endpoint = node.Peers.GetEndpoint("peer", "east");
        var proxy = endpoint.CreateProxy<IObservedRead>(strict);
        var pinned = peer.CreateProxy<IObservedRead>(strict);
        var timeout = TimeSpan.FromSeconds(5);
        var preparing = proxy.PrepareAsync(timeout, ct).AsTask();
        await wire.GrantAsync(0, 1, node.ResolveContract(typeof(IObservedRead)).Contract, 0x1000001);
        await preparing.WaitAsync(ct);
        await pinned.PrepareAsync(timeout, ct);
        var pending = proxy.Service.Load(ct).AsTask();
        await wire.ReadAsync(4, 0, 1);
        peer.Abort();
        await peer.Completion.WaitAsync(ct);
        await ExpectAsync<RpcDeliveryException>(() => pending.WaitAsync(ct), error => error.OutcomeUnknown);

        await ExpectAsync<SharpLinkException>(() => proxy.Service.Load(ct).AsTask(),
            error => error.Code == SharpLinkErrorCode.NotPrepared);
        await ExpectAsync<SharpLinkException>(() => pinned.Service.Load(ct).AsTask(),
            error => error.Code == SharpLinkErrorCode.Unavailable);
        await ExpectAsync<SharpLinkException>(() => endpoint.GetProxy<IObservedRead>().Load(ct).AsTask(),
            error => error.Code == SharpLinkErrorCode.Unavailable);
    }
}
