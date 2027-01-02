namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    public async Task CoordinatedPromotionRequiresExplicitApprovalAndPreservesTheOldStream()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var pipe = "n5-promote-" + Guid.NewGuid().ToString("N");
        var accepted = new TaskCompletionSource<PeerSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var verifier = SharpLinkAuthenticator.CreateServer((_, _) => ValueTask.FromResult(
            SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext("tenant", "shop", ["deploy"]))));
        RpcRollout? approval = null;
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).Authenticate("api", verifier)
            .AllowCoordinatedPromotion("api", (peer, offer, _) => ValueTask.FromResult(
                peer.Authentication?.HasScope("deploy") == true && offer.Contracts.Count == 1 ? approval : null))
            .OnPeerConnected(peer => { accepted.TrySetResult(peer); return default; }).Build();
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("hub", pipe).Authenticate("hub", verifier).Build();
        await using var service = await server.CreateServiceAsync<INodeV5Counter>(new Counter(1), Expose.On("api"), ct);
        await using var callback = await client.CreateServiceAsync<INodeV5Counter>(new Counter(2), Expose.On("hub"), ct);
        var staged = await service.StageServiceAsync(new Counter(11), cancellationToken: ct);
        var local = await callback.StageServiceAsync(new Counter(22), cancellationToken: ct);
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var session = await client.OpenSessionAsync("hub", ct);
        var remote = await accepted.Task.WaitAsync(ct);
        var forward = session.GetProxy<INodeV5Counter>();
        var reverse = remote.GetProxy<INodeV5Counter>();
        await using var old = reverse.Count(2, ct).GetAsyncEnumerator(ct);
        Check(await old.MoveNextAsync() && old.Current == 2, "Old callback was not active.");
        await ExpectAsync<SharpLinkException>(() => session.PromoteTogetherAsync(local, ct).AsTask(),
            e => e.Code == SharpLinkErrorCode.AuthorizationDenied);
        Check(await forward.Add(0, ct) == 1 && await reverse.Add(0, ct) == 2, "Rejected joint operation changed a generation.");
        approval = staged;
        var result = await session.PromoteTogetherAsync(local, ct);
        Check(result.PeerReady && result.RecoveryError == null && result.Remote.PublisherEpoch == server.PublisherEpoch &&
            result.Remote.RegistrationId == service.RegistrationId && !result.Local.Retirement.ReferencesReleased,
            "Missing independent publication, peer recovery or old generation status.");
        Check(await forward.Add(31, ct) == 42 && await reverse.Add(20, ct) == 42, "A prepared view retained obsolete routes.");
        Check(await old.MoveNextAsync() && old.Current == 3 && !await old.MoveNextAsync(), "Existing stream did not retain its generation.");
        await result.Local.Retirement.WaitAsync(ct);
    }

    [Test]
    public async Task DiscoverySubscriptionSurvivesUnboundPublicationAndRouteReuse()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var pipe = "n5-catalog-" + Guid.NewGuid().ToString("N");
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api")
            .AllowDiscovery("api").UseLimits(new() { MaxRoutes = 5 }).Build();
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("hub", pipe).AllowAnonymous("hub").Build();
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var peer = await client.OpenSessionAsync("hub", ct);
        var published = peer.SchemaCatalogChanged;
        Check((await peer.ListSchemasAsync(ct)).Count == 0, "Unexpected initial schema.");
        await using var service = await server.CreateServiceAsync<INodeV5Counter>(new Counter(2), Expose.On("api"), ct);
        await published.WaitAsync(ct);
        var proxy = peer.GetProxy<INodeV5Counter>();
        for (var i = 0; i < 10; i++)
        {
            Check(await proxy.Add(40, ct) == 42, "Route slot was not recycled.");
            await peer.ReleaseBindingsAsync<INodeV5Counter>(ct);
        }
        var removed = peer.SchemaCatalogChanged;
        await service.RemoveServiceAsync(cancellationToken: ct);
        await removed.WaitAsync(ct);
        var closed = peer.SchemaCatalogChanged;
        await peer.DisposeAsync();
        await closed.WaitAsync(ct);
    }
}
