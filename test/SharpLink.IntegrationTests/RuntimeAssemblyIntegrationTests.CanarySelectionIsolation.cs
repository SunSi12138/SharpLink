using Microsoft.Extensions.DependencyInjection;
using static SharpLink.IntegrationTests.DynamicEndpointIntegrationTests;

namespace SharpLink.IntegrationTests;

public sealed partial class RuntimeAssemblyIntegrationTests
{
    [Test]
    [NotInParallel]
    [Arguments("a")]
    [Arguments("b")]
    public async Task PendingCanaryOnlyRejectsSharedBindsUsingItsSession(string selected)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        using var plugin = PluginBundle.Load("canary-selection-" + selected);
        Ensure(SharpLinkAssemblyManifestLoader.TryLoad(typeof(IShutdownCleanupProbe).Assembly,
            out var host).Succeeded, "generated host contract");
        var source = new FixedGeneratedManifestSource([host!]);
        await using var provider = new ServiceCollection().AddSingleton(TimeProvider.System).BuildServiceProvider();
        var a = NewNStudyServer(source, provider).UseTcp(0, IPAddress.Loopback);
        var aPort = ((IPEndPoint)a.Transport!.LocalEndPoint!).Port;
        await using var first = a.Build();
        var replies = new NStudyOutboundProbe(frame => frame.Header.Type == ContractBindingWire.BindAck);
        var listener = new NStudyFenceListener(
            new SocketServerTransportListener(new IPEndPoint(IPAddress.Loopback, 0)), replies);
        var bPort = ((IPEndPoint)listener.LocalEndPoint!).Port;
        await using var second = (SharpLinkServer)NewNStudyServer(source, provider).UseTransport(listener).Build();
        RegisterSchemaPlugin(second, plugin);
        await first.StartAsync(ct);
        await second.StartAsync(ct);
        await using var client = (SharpLinkClient)SharpLinkClientBuilder.Create().UseGeneratedManifestSource(source)
            .DisableImplicitContractBinding().DisableRequestTimeout()
            .UseAuthenticator(SharpLinkAuthenticator.CreateClient(static _ =>
                ValueTask.FromResult<ReadOnlyMemory<byte>>(NStudyAuthenticationPayload)))
            .UseEndpoints([Endpoint("a", aPort, "blue"), Endpoint("b", bPort, "green")],
                SharpLinkTransportFactories.Sockets())
            .UseEndpointSelector(new IdSelector("b"))
            .UseCluster(options =>
            {
                options.MinReadyEndpoints = 2;
                options.MaxConnections = 2;
                options.MaxConnectionsPerEndpoint = 1;
            }).Build();
        Ensure(client.RegisterAssembly(plugin.ContractAssembly).Succeeded, "install the canary declaration");
        await client.ConnectAsync(ct);
        await client.WaitForReadinessAsync(2, ct);
        var primary = CreatePreparedGeneratedProxy(client, plugin.ContractType);
        await primary.PrepareAsync(ct);
        var peers = client.GetVersionConnections();
        var b = peers.Single(peer => peer.EndpointId == "b");
        Ensure(b.TryGetConnection(out var busy), "B owns the canary");
        Ensure(peers.Single(peer => peer.EndpointId == "a").TryGetConnection(out var free), "A is ready");
        var initialBinds = busy.Session.ContractBindOperationForDiagnostics;
        var staged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loader = new SharedContractServiceLoadContext(plugin.ContractAssembly);
        try
        {
            var candidate = loader.LoadFromAssemblyPath(plugin.ServiceAssembly.Location);
            Ensure((await second.StageCanaryAsync(plugin.ServiceAssembly, candidate)).Succeeded, "publish R2 on B");
            client.UpdateEndpointSelector(new IdSelector(selected)).RequirePublished();
            replies.StartRecording();
            var canary = client.PrepareCanaryAsync(primary.ContractId, new SharpLinkWeightedGenerationRouter(),
                ct, b).AsTask();
            await replies.FlushEntered.Task.WaitAsync(ct);
            var balanced = client.CreateProxy<IShutdownCleanupProbe>(
                new RpcProxyOptions { BalancePreparedEndpoints = true });
            ((SharpLinkClient.PreparedContractSite)balanced.Channel).BeforePublishingPreparationForTests = (ack, token) =>
            {
                Ensure(free.Session.HasVersionSessionAuthority(ack.Authority), "A grants the sibling contract");
                staged.TrySetResult();
                return new ValueTask(release.Task.WaitAsync(token));
            };
            var leader = balanced.Service.TouchAsync(1, ct).AsTask();
            await staged.Task.WaitAsync(ct);
            var follower = balanced.Service.TouchAsync(2, ct).AsTask();
            var pin = client.GetProxy<IShutdownCleanupProbe>().TouchAsync(3, ct).AsTask();
            Ensure(client.ContractPrepareWaitersForDiagnostics == 3, "both selection modes join the same Bind");
            release.TrySetResult();
            var error = await CaptureSharpLinkException(leader.WaitAsync(ct));
            Ensure(error.Code == SharpLinkErrorCode.ResourceExhausted &&
                error.DetailCode == SharpLinkErrorDetails.Unspecified &&
                ReferenceEquals(error, await CaptureSharpLinkException(follower.WaitAsync(ct))),
                "the balanced callers share B's local control rejection");
            if (selected == "b")
                Ensure(ReferenceEquals(error, await CaptureSharpLinkException(pin.WaitAsync(ct))),
                    "the pin targeting B sees its original rejection");
            else
                Ensure(await pin.WaitAsync(ct) == 103, "the pin targeting A can bind after rollback");
            Ensure(!canary.IsCompleted && busy.Session.ContractBindOperationForDiagnostics == initialBinds + 1 &&
                free.Session.ContractBindOperationForDiagnostics == (selected == "a" ? 2UL : 1UL) &&
                client.ContractPrepareWaitersForDiagnostics == 0, "only A can bind again while the canary is pending");
            replies.Release();
            Ensure(await canary.WaitAsync(ct), "the unrelated canary still publishes on B");
        }
        finally
        {
            release.TrySetResult();
            replies.Release();
            loader.Unload();
        }
    }
}
