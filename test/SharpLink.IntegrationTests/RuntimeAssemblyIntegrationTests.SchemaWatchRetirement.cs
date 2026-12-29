using Microsoft.Extensions.DependencyInjection;
using SharpLink.DynamicClient;

namespace SharpLink.IntegrationTests;

public sealed partial class RuntimeAssemblyIntegrationTests
{
    [Test, NotInParallel]
    [Arguments("schema")]
    [Arguments("shared")]
    [Arguments("independent")]
    public async Task RolledBackSchemaSurvivesNewFingerprintBeforeCandidateInvalidation(string binding)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = guard.Token;
        var budget = TimeSpan.FromSeconds(5);
        using var original = PluginBundle.Load("watched-primary");
        using var third = PluginBundle.Load("watched-additive", replacement: true);
        const string service = "SharpLink.DynamicPlugin.RetiredConnectionService";
        original.InvokeServiceStatic(service, "ReleaseDispose");
        third.InvokeServiceStatic(service, "ReleaseDispose");
        third.ServiceAssembly.GetType(service, true)!.GetProperty("TouchOffset")!.SetValue(null, 120);
        Ensure(SharpLinkAssemblyManifestLoader.TryLoad(typeof(IShutdownCleanupProbe).Assembly, out var host).Succeeded,
            "static host");
        Ensure(SharpLinkAssemblyManifestLoader.TryLoad(original.ContractAssembly, out var source).Succeeded,
            "original declaration");
        var contract = source!.Contracts.Single(c => c.ContractType.FullName == PublishedPluginContract);
        var id = contract.ContractId;
        var baseline = new FixedGeneratedManifestSource([host!]);
        await using var provider = new ServiceCollection().AddSingleton(TimeProvider.System).BuildServiceProvider();
        var builder = NewNStudyServer(baseline, provider);
        builder.UseTcp(0, IPAddress.Loopback);
        builder.EnableSchemaIntrospection(options =>
        {
            options.Allow(id);
            options.Authorize = static identity => identity.Subject == "n-validation";
        });
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = (SharpLinkServer)builder.Build();
        RegisterSchemaPlugin(server, original);
        await server.StartAsync(ct);
        await using var client = binding switch
        {
            "schema" => NewSchemaCanaryClient(port),
            "shared" => NewNStudyClient(new FixedGeneratedManifestSource([source!]), port, null,
                dialer => typeof(SharpLinkClientBuilder).GetMethod(nameof(SharpLinkClientBuilder.RequireContract))!
                    .MakeGenericMethod(contract.ContractType).Invoke(dialer, null)),
            _ => NewNStudyClient(baseline, port, null)
        };
        if (binding == "independent")
            Ensure(client.RegisterAssembly(original.ContractAssembly).Succeeded, "dynamic typed registration");
        await client.ConnectAsync(ct);
        if (binding == "independent")
            await CreatePreparedGeneratedProxy(client, contract.ContractType).PrepareAsync(ct);
        var session = NStudyClientSession(client);
        var peer = NStudyServerConnection(server);
        var document = await client.GetSchemaAsync(id, ct);
        var view = SharpLinkDynamicClient.Create(client, document);
        await view.PrepareAsync(budget, ct);
        var policy = session.CapturePreparedRoute(id, schema: binding == "schema");
        var route = session.FindSchemaRoute(id, document.Entry.AssemblyHash) ?? policy;
        Ensure((binding == "independent") == !ReferenceEquals(policy, route) &&
               await ReadSchemaTouchAsync(view, ct) == 41, "R1 is validated");
        var loader = new SharedContractServiceLoadContext(original.ContractAssembly);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var publishing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var middle = loader.LoadFromAssemblyPath(original.ServiceAssembly.Location);
            var implementation = middle.GetType(service, true)!;
            implementation.GetMethod("ReleaseDispose")!.Invoke(null, null);
            implementation.GetProperty("TouchOffset")!.SetValue(null, 80);
            var weight = new SharpLinkWeightedGenerationRouter(100);
            client.WatchCanary(id, weight);
            Ensure((await server.StageCanaryAsync(original.ServiceAssembly, middle)).Succeeded, "stage R2");
            await WaitForNStudyAsync(() => policy.Candidate is not null && route.Candidate is not null, ct);
            var second = policy.Candidate!;
            Ensure(second.CanaryOwner == document.Entry.AssemblyHash &&
                   await ReadSchemaTouchAsync(view, ct) == (binding == "independent" ? 41 : 81),
                "R2 shares the original fingerprint");
            weight.RollbackToPrimary();
            Ensure(await ReadSchemaTouchAsync(view, ct) == 41, "roll back to R1 before retiring R2");

            // Let the server retire R2 but delay the session's exact token
            // notices until the client has seen the additive R3 catalog.
            Ensure(peer.PreparedBindings.Seal(second.Target), "own the R2 invalidation worker");
            server.ContractManifestPublishBarrierForTesting = () =>
            {
                publishing.TrySetResult();
                return resume.Task;
            };
            Ensure((await server.UnregisterAssemblyAsync(middle, budget, ct)).ReferencesReleased, "withdraw R2");
            await publishing.Task.WaitAsync(ct);
            Ensure(server.RegisterAssembly(third.ContractAssembly).Succeeded, "register additive R3");
            var owner = GetDynamicModule(server, third.ContractAssembly).Manifest.RpcAssemblyHash;
            Ensure(owner != document.Entry.AssemblyHash &&
                   (await server.StageCanaryAsync(original.ServiceAssembly, third.ServiceAssembly)).Succeeded,
                "stage R3 on the surviving R1");
            var target = server.ReadVersionTarget(third.ServiceAssembly, id);
            resume.TrySetResult();
            await client.WaitForRemoteContractAsync(id, owner, document.Entry.AssemblyHash, ct);
            var operations = session.ContractBindOperationForDiagnostics;
            Ensure(policy.Candidate == second && route.Candidate?.Target == second.Target &&
                   await ReadSchemaTouchAsync(view, ct) == 41, "the old view still selects the live R1");
            await ExpectStaleDocumentAsync(SharpLinkDynamicClient.Create(client, document), ct);
            Ensure(session.ContractBindOperationForDiagnostics == operations, "no extra grant during the gap");

            var tokens = new long[ContractBindingWire.BindingLimit];
            var count = peer.PreparedBindings.TakeInvalidated(tokens);
            Ensure(count == (binding == "independent" ? 2 : 1) &&
                   tokens.AsSpan(0, count).Contains(second.Token), "only the R2 grants await invalidation");
            await peer.Session.SendBindingInvalidationsAsync(tokens.AsMemory(0, count), ct);
            Ensure(peer.PreparedBindings.TakeInvalidated(tokens) == 0, "invalidations drained");
            await WaitForNStudyAsync(() => policy.Candidate?.Target == target && route.Candidate?.Target == target, ct);
            Ensure(route.Generation.VerifiedOwner == owner && await ReadSchemaTouchAsync(view, ct) == 41,
                "the latest verified catalog replaces the old fingerprint while rollback stays on R1");
            weight.CanaryWeightPercent = 100;
            Ensure(await ReadSchemaTouchAsync(view, ct) == (binding == "independent" ? 41 : 121) &&
                   await client.PromoteCanaryAsync(id, ct) && await ReadSchemaTouchAsync(view, ct) == 121,
                "only verified R3 grants may take over");
        }
        finally
        {
            resume.TrySetResult();
            server.ContractManifestPublishBarrierForTesting = null;
            loader.Unload();
        }
    }
}
