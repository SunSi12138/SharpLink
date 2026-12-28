namespace SharpLink.IntegrationTests;

public sealed partial class DynamicEndpointIntegrationTests
{
    [Test]
    [NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DefaultHandshakeShouldPrepareBothEndpointsBeforeTheFirstBalancedCall(bool resolved)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = guard.Token;
        await using var first = await TcpServerScope.StartAsync("first");
        await using var second = await TcpServerScope.StartAsync("second");
        var endpoints = new[] { Endpoint("first", first.Port, "blue"), Endpoint("second", second.Port, "green") };
        var builder = SharpLinkClientBuilder.Create().DisableRequestTimeout();
        if (resolved)
            builder.UseEndpointResolver(new ControllableResolver(new SharpLinkEndpointSnapshot(1, endpoints)),
                SharpLinkTransportFactories.Sockets());
        else
            builder.UseEndpoints(endpoints, SharpLinkTransportFactories.Sockets());
        await using var client = builder.UseLoadBalancing(SharpLinkLoadBalancingStrategy.RoundRobin)
            .UseCluster(options =>
            {
                options.MinReadyEndpoints = 2;
                options.MaxConnections = 2;
                options.MaxConnectionsPerEndpoint = 1;
            })
            .Build();

        await client.ConnectAsync(ct);
        await client.WaitForReadinessAsync(2, ct);
        var grants = client.GetVersionConnections().Select(CaptureHandshakeGrant).ToArray();
        Ensure(grants.Length == 2 && grants[0].Route.Acknowledgement.Authority != grants[1].Route.Acknowledgement.Authority,
            "both physical sessions have their own handshake grant before proxy creation");

        var proxy = client.CreateProxy<IConnectionBehaviorService>(new RpcProxyOptions { BalancePreparedEndpoints = true });
        var a = await proxy.Service.GetEndpointIdAsync().AsTask().WaitAsync(ct);
        var b = await proxy.Service.GetEndpointIdAsync().AsTask().WaitAsync(ct);
        Ensure((a, b) is ("first", "second") or ("second", "first"), "both handshake routes serve calls");
        foreach (var grant in grants)
            grant.AssertReused();
    }

    [Test]
    [NotInParallel]
    public async Task DefaultHandshakeShouldPrepareAReplacementSessionForTheExistingProxy()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = guard.Token;
        await using var first = await TcpServerScope.StartAsync("first");
        await using var replacement = await TcpServerScope.StartAsync("replacement");
        var resolver = new ControllableResolver(new SharpLinkEndpointSnapshot(1, [Endpoint("same", first.Port, "blue")]));
        await using var client = SharpLinkClientBuilder.Create().DisableRequestTimeout()
            .UseEndpointResolver(resolver, SharpLinkTransportFactories.Sockets())
            .Build();
        var proxy = client.CreateProxy<IConnectionBehaviorService>();
        await client.ConnectAsync(ct);
        var initial = CaptureHandshakeGrant(client.GetVersionConnections().Single());
        Ensure(await proxy.Service.GetEndpointIdAsync().AsTask().WaitAsync(ct) == "first", "original endpoint");
        initial.AssertReused();

        await resolver.PublishAndWaitAsync(new SharpLinkEndpointSnapshot(2, [Endpoint("same", replacement.Port, "blue")]));
        await client.WaitForReadinessAsync(1, ct);
        var current = CaptureHandshakeGrant(client.GetVersionConnections().Single());
        Ensure(current.Route.Acknowledgement.Authority != initial.Route.Acknowledgement.Authority,
            "the same endpoint ID at a different address receives a fresh physical grant");
        Ensure(await proxy.Service.GetEndpointIdAsync().AsTask().WaitAsync(ct) == "replacement",
            "the existing proxy uses the replacement without explicit preparation");
        current.AssertReused();
    }

    private static HandshakeGrant CaptureHandshakeGrant(SharpLinkVersionConnection selector)
    {
        Ensure(selector.TryGetConnection(out var peer), "endpoint owns a ready session");
        var loaded = SharpLinkAssemblyManifestLoader.TryLoad(typeof(IConnectionBehaviorService).Assembly, out var manifest);
        Ensure(loaded.Succeeded, "generated test manifest");
        var id = manifest!.Contracts.Single(contract => contract.ContractType == typeof(IConnectionBehaviorService)).ContractId;
        var session = peer.Session;
        Ensure(session.TryCaptureHandshakeRoute(id, manifest.RpcAssemblyHash, out var route),
            "readiness includes the generated service route");
        return new(session, route, session.ContractBindOperationForDiagnostics);
    }

    private sealed record HandshakeGrant(RpcSession Session, PreparedContractRoute Route, ulong Operations)
    {
        public void AssertReused()
        {
            Ensure(Session.ContractBindOperationForDiagnostics == Operations &&
                   ReferenceEquals(Session.CapturePreparedRoute(Route.Acknowledgement.Contract), Route),
                "the first call reuses the handshake grant without another Bind");
        }
    }
}
