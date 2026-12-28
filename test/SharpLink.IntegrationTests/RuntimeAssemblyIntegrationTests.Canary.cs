using System.Reflection;
using Microsoft.Extensions.DependencyInjection;

namespace SharpLink.IntegrationTests;

public sealed partial class RuntimeAssemblyIntegrationTests
{
    [Test]
    [NotInParallel]
    public async Task ColdBindAcceptsAdditionalDeclarationsAndRejectsSignatureDrift()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        using var local = PluginBundle.Load("additive-client", loadService: false);
        using var remote = PluginBundle.Load("additive-server", replacement: true);
        await using var harness = await DynamicHarness.CreateAsync(
            configureClient: static builder => builder.DisableImplicitContractBinding());
        Ensure(harness.Client.RegisterAssembly(local.ContractAssembly).Succeeded &&
               harness.Server.RegisterAssembly(remote.ContractAssembly).Succeeded &&
               harness.Server.RegisterAssembly(remote.ServiceAssembly).Succeeded,
            "different generated assembly revisions register independently");
        var proxy = CreatePreparedGeneratedProxy(harness.Client, local.ContractType);
        var serverHash = GetDynamicModule(harness.Server, remote.ContractAssembly).Manifest.RpcAssemblyHash;
        var manifest = GetDynamicModule(harness.Client, local.ContractAssembly).Manifest;
        Ensure(serverHash != manifest.RpcAssemblyHash, "assembly fingerprints differ");
        await harness.Client.WaitForRemoteContractAsync(proxy.ContractId, serverHash, ct);
        var session = NStudyClientSession((SharpLinkClient)harness.Client);
        var peer = NStudyServerConnection((SharpLinkServer)harness.Server);
        var methods = manifest.Contracts.Single(item => item.ContractId == proxy.ContractId).Methods;
        var method = methods.Single(item => item.Name == "UnaryAsync");
        var signature = new HandshakeMethod(method.MethodId, method.SignatureHash);
        Ensure(method.SignatureHash != 0, "the generated signature is available for cross-revision binding");

        // Project a client that knows only UnaryAsync onto the larger service.
        var request = new ContractBind(proxy.ContractId, manifest.RpcAssemblyHash, default) { Methods = [signature] };
        var subset = await session.PrepareContractBindingAsync(request, ct);
        var route = session.CapturePreparedRoute(proxy.ContractId);
        Ensure(subset.Status == ContractBindStatus.Bound && subset.Routes is [var single] &&
               single.MethodId == method.MethodId && route.GetRouteId(method.MethodId) == single.RouteId &&
               peer.PreparedBindings.Snapshot() == (1, 0, 0),
            "an older client gets only its declared method on the newer service");
        var omitted = methods.Single(item => item.Name == "NotifyAsync");
        try
        {
            _ = route.GetRouteId(omitted.MethodId);
            throw new InvalidOperationException("A method omitted by the client must not receive a route.");
        }
        catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.Unimplemented) { }

        var missingId = 1L;
        while (methods.Any(item => item.MethodId == missingId))
            missingId++;
        var missing = await session.PrepareContractBindingAsync(request with
        {
            Methods = [signature, new HandshakeMethod(missingId, method.SignatureHash)]
        }, ct);
        Ensure(missing.Status == ContractBindStatus.Incompatible &&
               session.CapturePreparedBinding(proxy.ContractId) == subset.BindingId &&
               peer.PreparedBindings.Snapshot() == (1, 0, 0),
            "one missing method rejects the entire declaration without displacing the subset");

        await proxy.PrepareAsync(ct);
        var original = session.CapturePreparedBinding(proxy.ContractId);
        Ensure(original != subset.BindingId && !route.IsOpenOn(session) &&
               session.CapturePreparedRoute(proxy.ContractId).GetRouteId(omitted.MethodId) != default,
            "the full generated declaration supersedes the subset and binds its additional methods");
        var rejected = await session.PrepareContractBindingAsync(new ContractBind(proxy.ContractId,
            manifest.RpcAssemblyHash, default)
        {
            Methods = [new HandshakeMethod(method.MethodId, method.SignatureHash ^ 1UL)]
        }, ct);
        Ensure(rejected.Status == ContractBindStatus.Incompatible &&
               session.CapturePreparedBinding(proxy.ContractId) == original &&
               await InvokeValueTaskAsync<int>(proxy.Service, local.ContractType, "UnaryAsync", 41, ct) == 42,
            "signature drift cannot replace an additive grant");
    }

    [Test]
    [NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public async Task SameSessionCanaryRoutesConcurrentCallsAndUnloadsDrainedGeneration(bool watchCatalog)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = guard.Token;
        using var contracts = PluginBundle.Load("canary-contract", loadService: false);
        var path = Path.Combine(Path.GetDirectoryName(contracts.ContractAssembly.Location)!,
            "SharpLink.DynamicPlugin.Services.dll");
        var candidateContext = new SharedContractServiceLoadContext(contracts.ContractAssembly);
        try
        {
            var candidate = candidateContext.LoadFromAssemblyPath(path);
            Ensure(SharpLinkAssemblyManifestLoader.TryLoad(typeof(IShutdownCleanupProbe).Assembly,
                out var staticManifest).Succeeded, "generated test host manifest");
            var source = new FixedGeneratedManifestSource([staticManifest!]);
            await using var provider = new ServiceCollection().AddSingleton(TimeProvider.System).BuildServiceProvider();
            var builder = NewNStudyServer(source, provider);
            builder.UseTcp(0, IPAddress.Loopback);
            var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
            await using var server = (SharpLinkServer)builder.Build();
            await using var client = NewNStudyClient(source, port, memoryName: null);
            Ensure(server.RegisterAssembly(contracts.ContractAssembly).Succeeded &&
                   client.RegisterAssembly(contracts.ContractAssembly).Succeeded,
                "both endpoints register the shared contract");
            var proxy = CreatePreparedGeneratedProxy(client, contracts.ContractType);
            var weak = await ExerciseCanaryAsync(server, client, contracts, candidate, proxy, watchCatalog, ct);
            for (var attempt = 0; weak.IsAlive && attempt < 30; attempt++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                if (weak.IsAlive)
                    await Task.Delay(25, ct);
            }
            Ensure(!weak.IsAlive, "the primary ALC is collectible while the candidate serves the same proxy");
            Ensure(await InvokeValueTaskAsync<int>(proxy.Service, contracts.ContractType, "UnaryAsync", 5, ct) == 6,
                "the promoted binding still works after collection");

            var discardContext = new SharedContractServiceLoadContext(contracts.ContractAssembly);
            try
            {
                var discarded = discardContext.LoadFromAssemblyPath(path);
                var original = NStudyClientSession(client).CapturePreparedBinding(proxy.ContractId);
                Ensure((await server.StageCanaryAsync(candidate, discarded)).Succeeded &&
                       await client.PrepareCanaryAsync(proxy.ContractId, new SharpLinkWeightedGenerationRouter(), ct),
                    "the promoted binding can be paired with another generation");
                Ensure(await client.DiscardCanaryAsync(proxy.ContractId, ct) &&
                       (await server.UnregisterAssemblyAsync(discarded, TimeSpan.FromSeconds(5), ct)).ReferencesReleased,
                    "an abandoned candidate is released without retiring the primary");
                Ensure(NStudyClientSession(client).CapturePreparedBinding(proxy.ContractId) == original &&
                       await InvokeValueTaskAsync<int>(proxy.Service, contracts.ContractType, "UnaryAsync", 6, ct) == 7,
                    "discard preserves the original grant");
            }
            finally { discardContext.Unload(); }
        }
        finally { candidateContext.Unload(); }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<WeakReference> ExerciseCanaryAsync(SharpLinkServer server, SharpLinkClient client,
        PluginBundle contracts, Assembly candidate, PreparedGeneratedProxy proxy, bool watchCatalog, CancellationToken ct)
    {
        var loader = new SharedContractServiceLoadContext(contracts.ContractAssembly);
        var weak = new WeakReference(loader);
        var primary = loader.LoadFromAssemblyPath(candidate.Location);
        const string serviceName = "SharpLink.DynamicPlugin.DynamicPluginService";
        var before = primary.GetType(serviceName, throwOnError: true)!;
        var after = candidate.GetType(serviceName, throwOnError: true)!;
        IAsyncEnumerator<int>? stream = null;
        try
        {
            Ensure(server.RegisterAssembly(primary).Succeeded, "primary registered");
            await server.StartAsync(ct);
            await client.ConnectAsync(ct);
            await proxy.PrepareAsync(ct);
            var session = NStudyClientSession(client);
            var route = session.CapturePreparedRoute(proxy.ContractId);
            var block = InvokeValueTaskAsync<int>(proxy.Service, contracts.ContractType, "BlockAsync", ct).AsTask();
            await ((Task)before.GetProperty("BlockStarted")!.GetValue(null)!).WaitAsync(ct);
            before.GetMethod("HoldServerOutputResource")!.Invoke(null, null);
            stream = InvokeStream(proxy.Service, contracts.ContractType, "ServerStreamAsync", 2, ct)
                .GetAsyncEnumerator(ct);
            Ensure(await stream.MoveNextAsync() && stream.Current == 0, "R1 stream is active");
            var policy = new SharpLinkWeightedGenerationRouter();
            if (watchCatalog)
                client.WatchCanary(proxy.ContractId, policy);
            var staged = await ((ISharpLinkServer)server).StageCanaryAsync(primary, candidate);
            Ensure(staged.Succeeded, $"compatible candidate staged {staged.Error}");
            if (watchCatalog)
                await WaitForNStudyAsync(() => route.Candidate is not null, ct);
            else
                Ensure(await client.PrepareCanaryAsync(proxy.ContractId, policy, ct), "candidate bound");
            var next = route.Candidate!;
            Ensure(route.IsOpenOn(session) && next.IsOpenOn(session) && route.Token != next.Token &&
                   route.Target.Publication < next.Target.Publication, "both grants are live on one session");
            var binds = session.ContractBindOperationForDiagnostics;
            foreach (var weight in new[] { 10, 50, 0, 100 })
            {
                var oldHits = NStudyCount(before, "Notifications");
                var newHits = NStudyCount(after, "Notifications");
                if (weight == 0)
                    policy.RollbackToPrimary();
                else
                    policy.CanaryWeightPercent = weight;
                await Task.WhenAll(Enumerable.Range(0, 8).Select(async _ =>
                {
                    for (var i = 0; i < 25; i++)
                        await InvokeValueTaskAsync(proxy.Service, contracts.ContractType, "NoReturnAsync", 1, ct);
                }));
                Ensure(NStudyCount(before, "Notifications") - oldHits == 200 - weight * 2 &&
                       NStudyCount(after, "Notifications") - newHits == weight * 2,
                    $"exact {weight}% traffic split across eight callers");
                Ensure(session.ContractBindOperationForDiagnostics == binds &&
                       ReferenceEquals(session, NStudyClientSession(client)), "local split uses no bind or reconnect");
            }
            Ensure(await client.PromoteCanaryAsync(proxy.ContractId, ct), "candidate promoted");
            var drain = server.UnregisterAssemblyAsync(primary, TimeSpan.FromSeconds(10), ct).AsTask();
            Ensure(!drain.IsCompleted && session.CapturePreparedBinding(proxy.ContractId) == next.Token &&
                   await InvokeValueTaskAsync<int>(proxy.Service, contracts.ContractType, "UnaryAsync", 10, ct) == 11,
                "new calls continue while old unary and stream drain");
            before.GetMethod("ReleaseBlock")!.Invoke(null, null);
            Ensure(await block.WaitAsync(ct) == 42 && !drain.IsCompleted, "stream still pins R1");
            before.GetMethod("ReleaseServerOutput")!.Invoke(null, null);
            before.GetMethod("FinishServerOutputCleanup")!.Invoke(null, null);
            Ensure(await stream.MoveNextAsync() && stream.Current == 1 && !await stream.MoveNextAsync(),
                "old stream completes normally");
            Ensure((await drain.WaitAsync(ct)).ReferencesReleased, "old registration released");
            return weak;
        }
        finally
        {
            before.GetMethod("ReleaseBlock")!.Invoke(null, null);
            before.GetMethod("ReleaseServerOutput")!.Invoke(null, null);
            before.GetMethod("FinishServerOutputCleanup")!.Invoke(null, null);
            if (stream is not null)
                await stream.DisposeAsync();
            loader.Unload();
        }
    }
}
