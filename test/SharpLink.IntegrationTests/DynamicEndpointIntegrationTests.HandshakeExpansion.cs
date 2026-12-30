namespace SharpLink.IntegrationTests;

public sealed partial class DynamicEndpointIntegrationTests
{
    [Test]
    [NotInParallel]
    public async Task AutomaticBalancingUsesTheNewHandshakeGrantAtReadinessWhileTheOriginalStreamStaysOpen()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var listener = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .ReplaceService<IConnectionBehaviorService>(new ConnectionBehaviorService
            {
                EndpointId = "first",
                ContinueSlowRange = release.Task
            });
        var a = Endpoint("first", ((IPEndPoint)listener.Transport!.LocalEndPoint!).Port, "blue");
        await using var first = listener.Build();
        await first.StartAsync(ct);
        await using var second = await TcpServerScope.StartAsync("second", TimeProvider.System);
        var b = Endpoint("second", second.Port, "green");
        var resolver = new ControllableResolver(new SharpLinkEndpointSnapshot(1, [a]));
        await using var client = (SharpLinkClient)SharpLinkClientBuilder.Create().DisableRequestTimeout()
            .RequireContract<IConnectionBehaviorService>()
            .UseEndpointResolver(resolver, SharpLinkTransportFactories.Sockets())
            .UseReconnectPolicy(RefillPolicy)
            .UseEndpointSelector(new IdSelector("second"))
            .UseCluster(options =>
            {
                options.MinReadyEndpoints = 2;
                options.MaxConnections = 2;
                options.MaxConnectionsPerEndpoint = 1;
            })
            .Build();

        await client.ConnectAsync(ct);
        var options = new RpcProxyOptions { BalancePreparedEndpoints = true };
        var automatic = client.CreateProxy<IConnectionBehaviorService>(options);
        var initial = CaptureHandshakeGrant(client.GetVersionConnections().Single());
        Ensure(await automatic.Service.GetEndpointIdAsync().AsTask().WaitAsync(ct) == "first", "warm site on A");
        var strict = await PrepareBalancedProxyAsync(client);
        var manual = client.CreateProxy<IConnectionBehaviorService>(options);
        await manual.PrepareAsync(TimeSpan.FromSeconds(4), ct);
        await using var stream = automatic.Service.SlowRangeAsync(2, 0, ct).GetAsyncEnumerator(ct);
        Ensure(await stream.MoveNextAsync() && stream.Current == 0, "open stream on A");
        try
        {
            await resolver.PublishAndWaitAsync(new SharpLinkEndpointSnapshot(2, [a, b]));
            await client.WaitForReadinessAsync(2, ct);
            var added = client.GetVersionConnections().Select(CaptureHandshakeGrant)
                .Single(grant => !ReferenceEquals(grant.Session, initial.Session));

            Ensure(await automatic.Service.GetEndpointIdAsync().AsTask().WaitAsync(ct) == "second",
                "the first call at readiness admits B despite A retaining its original grant");
            Ensure(await strict.Service.GetEndpointIdAsync().AsTask().WaitAsync(ct) == "first",
                "the strict handle still sees only the explicitly prepared cohort");
            Ensure(await manual.Service.GetEndpointIdAsync().AsTask().WaitAsync(ct) == "first",
                "the manually prepared handle retains its original cohort");
            Ensure(client.GetAutomaticSiteForTesting<IConnectionBehaviorService>() is null &&
                   initial.Operations == 0 && added.Operations == 0, "neither a worker nor a Bind was required");
            await strict.PrepareAsync(TimeSpan.FromSeconds(4), ct);
            Ensure(await strict.Service.GetEndpointIdAsync().AsTask().WaitAsync(ct) == "second",
                "an explicit Prepare also reuses the grant on B");
            initial.AssertReused();
            added.AssertReused();
        }
        finally { release.TrySetResult(); }

        Ensure(await stream.MoveNextAsync() && stream.Current == 1 && !await stream.MoveNextAsync(),
            "the original stream finishes on A");
    }
}
