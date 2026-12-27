namespace SharpLink.IntegrationTests;

public sealed partial class DynamicEndpointIntegrationTests
{
    [Test]
    [NotInParallel]
    public async Task AutoPrepareShouldRequireAnExplicitBalancedPrepareAndDrainOnStop()
    {
        await using var first = await TcpServerScope.StartAsync("first");
        await using var replacement = await TcpServerScope.StartAsync("replacement");
        var resolver = new ControllableResolver(new SharpLinkEndpointSnapshot(1, [Endpoint("same", first.Port, "blue")]));
        await using var client = SharpClientBuilder.Create().DisableRequestTimeout()
            .UseEndpointResolver(resolver, SharpLinkTransportFactories.Sockets())
            .Build();
        var implementation = (SharpLinkClient)client;
        var local = client.GetLocalContract<IConnectionBehaviorService>();
        var invalid = new RpcProxyOptions { AutoPrepareNewConnections = true };
        RequireBalanced(() => client.CreateProxy<IConnectionBehaviorService>(invalid));
        RequireBalanced(() => client.CreateContractChannel(local, invalid));

        var channel = client.CreateContractChannel(local, new RpcProxyOptions
        {
            BalancePreparedEndpoints = true,
            AutoPrepareNewConnections = true
        });
        var proxy = client.CreateProxy<IConnectionBehaviorService>(new RpcProxyOptions { BalancePreparedEndpoints = true });
        var timeout = TimeSpan.FromSeconds(4);
        await CaptureSharpLinkException(channel.PrepareAsync(timeout).AsTask());
        await client.ConnectAsync();
        await EnsureUnpreparedRouteAsync(proxy.Service);
        Ensure(implementation.GetAutomaticSiteForTesting<IConnectionBehaviorService>() is null && first.OpenBindings == 0,
            "neither a failed Prepare nor connectivity enrolls the contract");
        await channel.PrepareAsync(timeout);
        Ensure(await proxy.Service.GetEndpointIdAsync() == "first", "the generated and manual callers share a cohort");

        var staged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var site = implementation.GetAutomaticSiteForTesting<IConnectionBehaviorService>()!;
        site.BeforePublishingPreparationForTests = async (_, token) =>
        {
            staged.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            finally { canceled.TrySetResult(); }
        };
        await resolver.PublishAndWaitAsync(new SharpLinkEndpointSnapshot(2, [Endpoint("same", replacement.Port, "blue")]));
        await staged.Task.WaitAsync(timeout);
        await EnsureUnpreparedRouteAsync(proxy.Service);
        Ensure(replacement.OpenBindings == 1, "the reused endpoint ID requires a fresh physical binding");
        await client.StopAsync().AsTask().WaitAsync(timeout);
        Ensure(canceled.Task.IsCompletedSuccessfully && implementation.ContractPrepareWaitersForDiagnostics == 0,
            "Stop cancels the staged publication and drains the automatic waiter");
        await WaitUntilAsync(() => replacement.ActiveConnections == 0 && first.ActiveConnections == 0, timeout);

        static void RequireBalanced(Action create)
        {
            try { create(); }
            catch (ArgumentException error) when (error.ParamName == "options") { return; }
            throw new Exception("AutoPrepareNewConnections must reject a pinned proxy or channel.");
        }
    }
}
