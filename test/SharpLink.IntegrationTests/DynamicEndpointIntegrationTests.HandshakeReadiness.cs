using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed partial class DynamicEndpointIntegrationTests
{
    [Test]
    [NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public async Task FirstHandshakeCallDoesNotNeedAColdPreparationWaiter(bool balanced)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var clock = new ManualTimeProvider();
        await using var first = await TcpServerScope.StartAsync("first", clock);
        await using var second = await TcpServerScope.StartAsync("second", clock);
        await using var client = (SharpLinkClient)SharpLinkClientBuilder.Create().DisableRequestTimeout()
            .UseTimeProvider(clock).RequireContract<IConnectionBehaviorService>()
            .UseEndpoints([Endpoint("first", first.Port, "blue"), Endpoint("second", second.Port, "green")],
                SharpLinkTransportFactories.Sockets())
            .UseEndpointSelector(new IdSelector("second"))
            .UseCluster(options =>
            {
                options.MinReadyEndpoints = 2;
                options.MaxConnections = 2;
                options.MaxConnectionsPerEndpoint = 1;
            }).Build();
        await client.ConnectAsync(ct);
        await client.WaitForReadinessAsync(2, ct);
        var cold = client.CreateProxy<ITestService>();
        var staged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ((SharpLinkClient.PreparedContractSite)cold.Channel).BeforePublishingPreparationForTests = (_, token) =>
        {
            staged.TrySetResult();
            return new ValueTask(release.Task.WaitAsync(token));
        };
        var waiters = Enumerable.Range(0, 64).Select(i => cold.Service.AddAsync(i, 1).AsTask()).ToArray();
        try
        {
            await staged.Task.WaitAsync(ct);
            Ensure(client.ContractPrepareWaitersForDiagnostics == 64, "all cold waiters are occupied");
            var grants = client.GetVersionConnections().Select(CaptureHandshakeGrant).ToArray();
            var full = await CaptureSharpLinkException(client.GetProxy<IJsonGateway>().AddAsync(0, 0).AsTask().WaitAsync(ct));
            Ensure(full.Code == SharpLinkErrorCode.ResourceExhausted, "a new Bind still needs a waiter");
            var strict = client.CreateProxy<IConnectionBehaviorService>(new RpcProxyOptions
            {
                RequireExplicitPreparation = true,
                BalancePreparedEndpoints = balanced
            });
            await EnsureUnpreparedRouteAsync(strict.Service);
            var service = balanced
                ? client.CreateProxy<IConnectionBehaviorService>(new RpcProxyOptions { BalancePreparedEndpoints = true }).Service
                : client.GetProxy<IConnectionBehaviorService>();
            Ensure(await service.GetEndpointIdAsync().AsTask().WaitAsync(ct) == "second",
                "the first automatic call selects a handshake grant");
            client.UpdateEndpointSelector(new IdSelector("first")).RequirePublished();
            Ensure(await strict.Service.GetEndpointIdAsync().AsTask().WaitAsync(ct) == (balanced ? "first" : "second"),
                "the shared publication preserves the selected pin or the whole balanced cohort");
            foreach (var grant in grants)
                grant.AssertReused();
            Ensure(client.ContractPrepareWaitersForDiagnostics == 64 && waiters.All(static call => !call.IsCompleted),
                "grant reuse leaves the unrelated preparation intact");
        }
        finally { release.TrySetResult(); }

        Ensure((await Task.WhenAll(waiters).WaitAsync(ct)).SequenceEqual(Enumerable.Range(1, 64)) &&
            client.ContractPrepareWaitersForDiagnostics == 0, "all original waiters complete");
    }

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
