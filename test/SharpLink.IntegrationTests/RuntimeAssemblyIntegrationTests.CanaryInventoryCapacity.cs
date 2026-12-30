using Microsoft.Extensions.DependencyInjection;

namespace SharpLink.IntegrationTests;

public sealed partial class RuntimeAssemblyIntegrationTests
{
    [Test, NotInParallel]
    [Arguments(19, 1)]
    [Arguments(20, 1)]
    [Arguments(20, 2)]
    public async Task WatchRetriesOnlyTransientInventoryContentionAndResumesAfterCatalogChange(
        int count, int connections)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = guard.Token;
        using var plugin = PluginBundle.Load("inventory-watch");
        const string service = "SharpLink.DynamicPlugin.RetiredConnectionService";
        plugin.InvokeServiceStatic(service, "ReleaseDispose");
        var type = plugin.GetContractType(PublishedPluginContract);
        Ensure(SharpLinkAssemblyManifestLoader.TryLoad(plugin.ContractAssembly, out var source).Succeeded,
            "generated declaration");
        var id = source!.Contracts.Single(c => c.ContractType == type).ContractId;
        await using var provider = new ServiceCollection().AddSingleton(TimeProvider.System).BuildServiceProvider();
        // The collectible plugin is already loaded. Keep it out of the static
        // manifest source so its services can be staged through the registry.
        Ensure(SharpLinkAssemblyManifestLoader.TryLoad(typeof(IShutdownCleanupProbe).Assembly, out var host).Succeeded,
            "generated host declaration");
        var builder = NewNStudyServer(new FixedGeneratedManifestSource([host!]), provider)
            .DisableAutomaticServiceRegistration().UseTcp(0, IPAddress.Loopback);
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = (SharpLinkServer)builder.Build();
        RegisterSchemaPlugin(server, plugin);
        await server.StartAsync(ct);
        var unpadded = ServerRegistryTestAccessor.Services(server);
        var sends = new NStudyOutboundProbe(frame => count == 19 && frame.Header.Type == ContractBindingWire.InventoryQuery);
        await using var client = NewNStudyClient(new FixedGeneratedManifestSource([source!]), port, null, dialer =>
        {
            dialer.UseProtocol(options => options.MaxFramePayloadBytes = 1024);
            if (connections > 1)
                dialer.UseConnectionPool(options => options.MinConnections = options.MaxConnections = connections);
            typeof(SharpLinkClientBuilder).GetMethod(nameof(SharpLinkClientBuilder.RequireContract))!
                .MakeGenericMethod(type).Invoke(dialer, null);
        }, transport => new NStudyFenceTransportFactory(transport, sends));
        var loader = new SharedContractServiceLoadContext(plugin.ContractAssembly);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var publishing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            // Both catalogs fit the 1 KiB bootstrap. Inventory costs 80 + 48*N.
            PadManifest(server, count);
            await client.ConnectAsync(ct);
            await WaitForNStudyAsync(() => client.GetVersionConnections().Count == connections, ct);
            var selectors = client.GetVersionConnections();
            var routes = selectors.Select(selector =>
            {
                if (!selector.TryGetConnection(out var connection))
                    throw new InvalidOperationException("No ready physical connection.");
                return connection.Session.CapturePreparedRoute(id);
            }).ToArray();
            Ensure(routes.Length == connections, "each peer owns a distinct R1 grant");
            var proxy = typeof(SharpLinkClient).GetMethod(nameof(SharpLinkClient.GetProxy))!
                .MakeGenericMethod(type).Invoke(client, null)!;
            var router = new SharpLinkWeightedGenerationRouter(100);
            int Queries() => sends.Flushed.Count(frame => frame.Header.Type == ContractBindingWire.InventoryQuery);
            sends.StartRecording();
            if (count == 19)
            {
                // Keep the local inventory slot busy for the first watch attempt.
                var query = client.QueryPeerVersionInventoryAsync(selectors[0], ct).AsTask();
                await sends.FlushEntered.Task.WaitAsync(ct);
                client.WatchCanary(id, router, selectors[0]);
                await WaitForNStudyAsync(() => routes[0].Generation.Watcher?.RetryPending == true, ct);
                sends.Release();
                Ensure((await query.WaitAsync(ct)).Registrations.Count == 19, "19 inventory entries fit");
                await WaitForNStudyAsync(() => Queries() == 2, ct);
            }
            else
            {
                for (var index = 0; index < connections; index++)
                {
                    var route = routes[index];
                    client.WatchCanary(id, router, selectors[index]);
                    await WaitForNStudyAsync(() => route.Generation.Watcher?.InventoryFullAt is not null, ct);
                }
                // An explicit request still goes to the peer and reports capacity.
                try
                {
                    await client.PrepareCanaryAsync(id, router, ct, selectors[0]);
                    throw new InvalidOperationException("A 20-entry inventory cannot fit.");
                }
                catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.ResourceExhausted) { }
                client.WatchCanary(id, router, selectors[0]);
                await WaitForNStudyAsync(() => routes[0].Generation.Watcher?.InventoryFullAt is not null, ct);
            }

            // Cover more than two former retry periods. A different session's
            // signal must not revive a known-full observation on the first one.
            await Task.Delay(TimeSpan.FromMilliseconds(650), ct);
            Ensure(Queries() == (count == 19 ? 2 : connections + 2) &&
                   await InvokeValueTaskAsync<int>(proxy, type, "TouchAsync", 1, ct) == 41,
                "watch is idle and the R1 service is still callable");

            ServerRegistryTestAccessor.PublishServices(server, unpadded);
            var second = loader.LoadFromAssemblyPath(plugin.ServiceAssembly.Location);
            var implementation = second.GetType(service, true)!;
            implementation.GetMethod("ReleaseDispose")!.Invoke(null, null);
            implementation.GetProperty("TouchOffset")!.SetValue(null, 80);
            server.ContractManifestPublishBarrierForTesting = () =>
            {
                publishing.TrySetResult();
                return resume.Task;
            };
            Ensure((await server.StageCanaryAsync(plugin.ServiceAssembly, second)).Succeeded, "publish R2");
            unpadded = ServerRegistryTestAccessor.Services(server);
            await publishing.Task.WaitAsync(ct);
            PadManifest(server, 19);
            resume.TrySetResult();
            await WaitForNStudyAsync(() => routes.All(route => route.Candidate is not null), ct);
            Ensure(await InvokeValueTaskAsync<int>(proxy, type, "TouchAsync", 1, ct) == 81,
                "the new catalog resumes every watch without a replacement policy");
        }
        finally
        {
            sends.Release();
            resume.TrySetResult();
            server.ContractManifestPublishBarrierForTesting = null;
            ServerRegistryTestAccessor.PublishServices(server, unpadded);
            loader.Unload();
        }
    }
}
