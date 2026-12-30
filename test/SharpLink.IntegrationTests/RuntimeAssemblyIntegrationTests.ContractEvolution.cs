using Microsoft.Extensions.DependencyInjection;

namespace SharpLink.IntegrationTests;

public sealed partial class RuntimeAssemblyIntegrationTests
{
    [Test]
    [NotInParallel]
    public async Task AdditiveRevisionsCoexistOnTheServerAndGrantOnlyEachCallersMethods()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = guard.Token;
        using var primary = PluginBundle.Load("evolve-server-r1");
        using var candidate = PluginBundle.Load("evolve-server-r2", replacement: true);
        using var oldCaller = PluginBundle.Load("evolve-client-r1", loadService: false);
        using var newCaller = PluginBundle.Load("evolve-client-r2", loadService: false, replacement: true);
        Ensure(SharpLinkAssemblyManifestLoader.TryLoad(typeof(IShutdownCleanupProbe).Assembly,
            out var staticManifest).Succeeded, "host manifest");
        var source = new FixedGeneratedManifestSource([staticManifest!]);
        await using var provider = new ServiceCollection().AddSingleton(TimeProvider.System).BuildServiceProvider();
        var builder = NewNStudyServer(source, provider);
        builder.UseTcp(0, IPAddress.Loopback);
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = (SharpLinkServer)builder.Build();
        await using var oldClient = NewNStudyClient(source, port, memoryName: null);
        await using var newClient = NewNStudyClient(source, port, memoryName: null);
        Ensure(server.RegisterAssembly(primary.ContractAssembly).Succeeded &&
               server.RegisterAssembly(primary.ServiceAssembly).Succeeded &&
               oldClient.RegisterAssembly(oldCaller.ContractAssembly).Succeeded &&
               newClient.RegisterAssembly(newCaller.ContractAssembly).Succeeded, "distinct runtime identities");
        var oldProxy = CreatePreparedGeneratedProxy(oldClient, oldCaller.ContractType);
        var newProxy = CreatePreparedGeneratedProxy(newClient, newCaller.ContractType);
        var id = oldProxy.ContractId;
        var oldManifest = GetDynamicModule(oldClient, oldCaller.ContractAssembly).Manifest;
        var newManifest = GetDynamicModule(newClient, newCaller.ContractAssembly).Manifest;
        var required = oldManifest.Contracts.Single(item => item.ContractId == id).Methods;
        var available = newManifest.Contracts.Single(item => item.ContractId == id).Methods;
        var added = available.Single(method => method.Name == "AddedAsync");
        Ensure(newProxy.ContractId == id && oldManifest.RpcAssemblyHash != newManifest.RpcAssemblyHash &&
               required.Count + 1 == available.Count &&
               required.All(method => method.SignatureHash != 0 && available.Any(current =>
                   current.MethodId == method.MethodId && current.SignatureHash == method.SignatureHash)),
            "R2 adds one method to this same generated contract");
        await server.StartAsync(ct);
        await oldClient.ConnectAsync(ct);
        await oldProxy.PrepareAsync(ct);
        var session = NStudyClientSession(oldClient);
        var original = session.CapturePreparedRoute(id);
        var first = original.GetRouteId(required.Single(method => method.Name == "UnaryAsync").MethodId);
        Ensure(first.IsValid && original.Target == server.ReadVersionTarget(primary.ServiceAssembly, id), "R1 granted");

        var registered = server.RegisterAssembly(candidate.ContractAssembly);
        Ensure(registered.Succeeded && server.ReadVersionTarget(primary.ServiceAssembly, id) == original.Target,
            $"install only R2 declarations without changing the active service: {registered.Error}");
        Ensure(server.RegisterAssembly(oldCaller.ContractAssembly).Error?.Code ==
               SharpLinkAssemblyRegistrationErrorCode.ContractConflict, "a duplicate copy is still a conflict");
        var staged = await server.StageCanaryAsync(primary.ServiceAssembly, candidate.ServiceAssembly);
        Ensure(staged.Succeeded, $"publish R2 services using exactly their own contract types: {staged.Error}");
        var target = server.ReadVersionTarget(candidate.ServiceAssembly, id);
        var router = new SharpLinkWeightedGenerationRouter(0);
        Ensure(await oldClient.PrepareCanaryAsync(id, router, ct), "old caller binds the shared subset");
        var next = original.Candidate!;
        Ensure(next.Target == target && next.Acknowledgement.Routes is { } shared &&
               shared.Length == required.Count && shared.All(route => route.MethodId != added.MethodId) &&
               original.GetRouteId(required.Single(method => method.Name == "UnaryAsync").MethodId) == first,
            "R1 routes remain stable and the candidate grants no extra method to this client");
        await InvokeValueTaskAsync(oldProxy.Service, oldCaller.ContractType, "NoReturnAsync", 1, ct);
        router.CanaryWeightPercent = 100;
        await InvokeValueTaskAsync(oldProxy.Service, oldCaller.ContractType, "NoReturnAsync", 2, ct);
        router.RollbackToPrimary();
        await InvokeValueTaskAsync(oldProxy.Service, oldCaller.ContractType, "NoReturnAsync", 4, ct);
        Ensure(primary.GetStaticInt("Notifications") == 5 && candidate.GetStaticInt("Notifications") == 2,
            "both generations and local rollback work through the same old proxy");

        await newClient.ConnectAsync(ct);
        await newProxy.PrepareAsync(ct);
        var modern = NStudyClientSession(newClient).CapturePreparedRoute(id);
        Ensure(modern.Target == target && modern.GetRouteId(added.MethodId).IsValid &&
               await InvokeValueTaskAsync<int>(newProxy.Service, newCaller.ContractType, "UnaryAsync", 40, ct) == 41 &&
               await InvokeValueTaskAsync<int>(newProxy.Service, newCaller.ContractType, "AddedAsync", 40, ct) == 42,
            "the new caller can use old and new methods while R1 is live");

        var held = InvokeValueTaskAsync<int>(oldProxy.Service, oldCaller.ContractType, "BlockAsync", ct).AsTask();
        try
        {
            await primary.GetStaticTask("BlockStarted").WaitAsync(ct);
            router.CanaryWeightPercent = 100;
            Ensure(await oldClient.PromoteCanaryAsync(id, ct), "promote with an R1 execution in progress");
            var drain = server.UnregisterAssemblyAsync(primary.ServiceAssembly, TimeSpan.FromSeconds(10), ct).AsTask();
            Ensure(!drain.IsCompleted && !held.IsCompleted &&
                   await InvokeValueTaskAsync<int>(oldProxy.Service, oldCaller.ContractType, "UnaryAsync", 12, ct) == 13,
                "the old execution holds R1 while its proxy uses the R2 subset");
            primary.ReleaseBlock();
            Ensure(await held.WaitAsync(ct) == 42 && (await drain.WaitAsync(ct)).ReferencesReleased,
                "R1 completes before the server releases its service assembly");
        }
        finally { primary.ReleaseBlock(); }
        Ensure((await server.UnregisterAssemblyAsync(primary.ContractAssembly, TimeSpan.FromSeconds(5), ct)).ReferencesReleased,
            "R2 services do not depend on the original contract assembly");
        Ensure(ReferenceEquals(session, NStudyClientSession(oldClient)) &&
               ReferenceEquals(next, session.CapturePreparedRoute(id)) &&
               await InvokeValueTaskAsync<int>(oldProxy.Service, oldCaller.ContractType, "UnaryAsync", 41, ct) == 42 &&
               await InvokeValueTaskAsync<int>(newProxy.Service, newCaller.ContractType, "AddedAsync", 41, ct) == 43,
            "both projections survive primary module retirement");

        var request = new ContractBind(id, oldManifest.RpcAssemblyHash, default);
        var legacy = await session.PrepareContractBindingAsync(request, ct);
        Ensure(legacy.Status == ContractBindStatus.Bound && legacy.Target == target &&
               legacy.Routes is { } routes && routes.Length == required.Count &&
               routes.All(route => route.MethodId != added.MethodId),
            "a legacy fingerprint-only request cannot gain the added method");

        // Publish a fresh service using R2's contract. Only the promoted R2 registration
        // retains the retired R1 fingerprint and its exact original method set.
        var loader = new SharedContractServiceLoadContext(candidate.ContractAssembly);
        try
        {
            var third = loader.LoadFromAssemblyPath(candidate.ServiceAssembly.Location);
            var restaged = await server.StageCanaryAsync(candidate.ServiceAssembly, third);
            Ensure(restaged.Succeeded, $"stage R3 after R1 has retired: {restaged.Error}");
            var thirdTarget = server.ReadVersionTarget(third, id);
            var rebound = await session.PrepareContractBindingAsync(request, ct);
            Ensure(rebound.Status == ContractBindStatus.Bound && rebound.Target == target &&
                   rebound.BindingId != legacy.BindingId && rebound.Routes is { } retained && retained.Length == required.Count &&
                   retained.Select(route => route.MethodId).ToHashSet().SetEquals(required.Select(item => item.MethodId)),
                "a fresh R1 fingerprint-only Bind still selects R2 with exactly the R1 methods");

            var exact = request with { Expected = thirdTarget };
            var refused = await session.PrepareContractBindingAsync(exact, ct);
            Ensure(refused.Status == ContractBindStatus.Incompatible &&
                   session.CapturePreparedBinding(id) == rebound.BindingId,
                "an exact R3 target cannot fall back to R2 or inherit R1's legacy grant");

            var method = required.Single(item => item.Name == "UnaryAsync");
            var invalid = await session.PrepareContractBindingAsync(request with
            {
                Methods = [new(method.MethodId, method.SignatureHash ^ 1UL)]
            }, ct);
            Ensure(invalid.Status == ContractBindStatus.Incompatible &&
                   session.CapturePreparedBinding(id) == rebound.BindingId,
                "a retained fingerprint does not excuse an incorrect method signature");
            var projected = await session.PrepareContractBindingAsync(exact with
            {
                Methods = [new(method.MethodId, method.SignatureHash)]
            }, ct);
            Ensure(projected.Status == ContractBindStatus.Bound && projected.Target == thirdTarget &&
                   projected.Routes is [var only] && only.MethodId == method.MethodId,
                "an explicit method signature binds R3 with just the requested route");
            Ensure((await server.UnregisterAssemblyAsync(third, TimeSpan.FromSeconds(5), ct)).ReferencesReleased,
                "release the staged service before unloading its context");
        }
        finally { loader.Unload(); }
    }

    [Test]
    [NotInParallel]
    public async Task ChangedResultWithTheSameGeneratedMethodIdFailsBeforePublication()
    {
        using var primary = PluginBundle.Load("signature-r1");
        await using var harness = await DynamicHarness.CreateAsync();
        await RegisterAllAsync(harness, primary);
        var server = (SharpLinkServer)harness.Server;
        var path = BuildPaths.Output("SharpLink.BreakingContracts");
        var loader = new PluginLoadContext("signature-breaking", path);
        try
        {
            var replacement = loader.LoadFromAssemblyPath(Path.Combine(path, "SharpLink.DynamicPlugin.Contracts.dll"));
            Ensure(SharpLinkAssemblyManifestLoader.TryLoad(replacement, out var manifest).Succeeded, "breaking fixture");
            var changed = manifest!.Contracts.Single();
            var known = GetDynamicModule(server, primary.ContractAssembly).Manifest.Contracts
                .Single(contract => contract.ContractId == changed.ContractId);
            var method = known.Methods.Single();
            var changedMethod = changed.Methods.Single();
            Ensure(changedMethod.MethodId == method.MethodId && changedMethod.SignatureHash != method.SignatureHash,
                "changing only the return type retains the generated method ID but changes the ABI");
            var target = server.ReadVersionTarget(primary.ServiceAssembly, changed.ContractId);
            var registration = server.RegisterAssembly(replacement);
            Ensure(!registration.Succeeded && registration.Error is
            { Code: SharpLinkAssemblyRegistrationErrorCode.MethodConflict } error &&
                   error.ContractId == changed.ContractId && error.MethodId == method.MethodId &&
                   error.MethodName == method.Name &&
                   server.ReadVersionTarget(primary.ServiceAssembly, changed.ContractId) == target,
                "reject signature drift transactionally and leave the original publication intact");
            var session = NStudyClientSession((SharpLinkClient)harness.Client);
            var refused = await session.PrepareContractBindingAsync(
                new ContractBind(changed.ContractId, manifest.RpcAssemblyHash, default)
                {
                    Methods = [new(changedMethod.MethodId, changedMethod.SignatureHash)]
                }, CancellationToken.None);
            Ensure(refused.Status == ContractBindStatus.Incompatible, "the wire declaration must also be rejected");
        }
        finally { loader.Unload(); }
    }
}
