using Microsoft.Extensions.DependencyInjection;

namespace SharpLink.IntegrationTests;

public sealed partial class RuntimeAssemblyIntegrationTests
{
    [Test]
    [NotInParallel]
    public async Task OlderGeneratedSubsetBindsPrimaryBeforeChoosingAStagedCompatibleRevision()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        using var local = PluginBundle.Load("subset-client", loadService: false);
        using var remote = PluginBundle.Load("subset-server", replacement: true);
        var loader = new SharedContractServiceLoadContext(remote.ContractAssembly);
        try
        {
            var candidate = loader.LoadFromAssemblyPath(remote.ServiceAssembly.Location);
            var after = candidate.GetType("SharpLink.DynamicPlugin.DynamicPluginService", throwOnError: true)!;
            Ensure(SharpLinkAssemblyManifestLoader.TryLoad(typeof(IShutdownCleanupProbe).Assembly,
                out var staticManifest).Succeeded, "generated host manifest");
            var source = new FixedGeneratedManifestSource([staticManifest!]);
            await using var provider = new ServiceCollection().AddSingleton(TimeProvider.System).BuildServiceProvider();
            var builder = NewNStudyServer(source, provider);
            builder.UseTcp(0, IPAddress.Loopback);
            var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
            await using var server = (SharpLinkServer)builder.Build();
            await using var client = NewNStudyClient(source, port, memoryName: null);
            Ensure(server.RegisterAssembly(remote.ContractAssembly).Succeeded &&
                   server.RegisterAssembly(remote.ServiceAssembly).Succeeded &&
                   client.RegisterAssembly(local.ContractAssembly).Succeeded, "register different contract revisions");

            var proxy = CreatePreparedGeneratedProxy(client, local.ContractType);
            var id = proxy.ContractId;
            var original = server.ReadVersionTarget(remote.ServiceAssembly, id);
            var localManifest = GetDynamicModule(client, local.ContractAssembly).Manifest;
            var remoteManifest = GetDynamicModule(server, remote.ContractAssembly).Manifest;
            var expected = localManifest.Contracts.Single(item => item.ContractId == id).Methods;
            var added = remoteManifest.Contracts.Single(item => item.ContractId == id).Methods
                .Single(item => item.Name == "AddedAsync");
            Ensure(localManifest.RpcAssemblyHash != remoteManifest.RpcAssemblyHash &&
                   expected.All(method => method.MethodId != added.MethodId), "client knows only the older subset");

            await server.StartAsync(ct);
            Ensure((await server.StageCanaryAsync(remote.ServiceAssembly, candidate)).Succeeded,
                "the inventory already advertises a candidate before the old client connects");
            var staged = server.ReadVersionTarget(candidate, id);
            await client.ConnectAsync(ct);
            await proxy.PrepareAsync(ct);
            var session = NStudyClientSession(client);
            var route = session.CapturePreparedRoute(id);
            Ensure(route.Target == original && route.Acknowledgement.Routes?.Length == expected.Count,
                "first bind by method signatures stays on the compatible primary");
            await InvokeValueTaskAsync(proxy.Service, local.ContractType, "NoReturnAsync", 1, ct);
            var router = new SharpLinkWeightedGenerationRouter(100);
            Ensure(await client.PrepareCanaryAsync(id, router, ct) &&
                   route.Candidate is { } bound && bound.Target == staged &&
                   bound.Acknowledgement.Routes?.Length == expected.Count,
                "exact candidate binding gets only the old method set");
            var methods = new SharpLinkClient.ContractPreparationCell().GetMethods(
                localManifest.Contracts.Single(item => item.ContractId == id));
            foreach (var method in expected)
            {
                var slot = methods[method.MethodId].LocalMethodSlot;
                var left = route.Acknowledgement.Routes![slot];
                var right = route.Candidate!.Acknowledgement.Routes![slot];
                Ensure(left.MethodId == method.MethodId && right.MethodId == method.MethodId &&
                       left.RouteId != right.RouteId, "each receipt grants its own exact route at the same local slot");
            }
            await InvokeValueTaskAsync(proxy.Service, local.ContractType, "NoReturnAsync", 1, ct);
            router.RollbackToPrimary();
            await InvokeValueTaskAsync(proxy.Service, local.ContractType, "NoReturnAsync", 1, ct);
            Ensure(remote.GetStaticInt("Notifications") == 2 && NStudyCount(after, "Notifications") == 1,
                "the old caller controls the actual split while both versions are staged");
            Ensure(await client.PromoteCanaryAsync(id, ct) &&
                   (await server.UnregisterAssemblyAsync(remote.ServiceAssembly, TimeSpan.FromSeconds(5), ct))
                       .ReferencesReleased, "promotion drains the old publication");
            Ensure(await InvokeValueTaskAsync<int>(proxy.Service, local.ContractType, "UnaryAsync", 41, ct) == 42 &&
                   ReferenceEquals(session, NStudyClientSession(client)), "the subset remains callable on the same peer");
        }
        finally { loader.Unload(); }
    }
}
