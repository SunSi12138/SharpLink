using Microsoft.Extensions.DependencyInjection;
using SharpLink.DynamicClient;

namespace SharpLink.IntegrationTests;

public sealed partial class RuntimeAssemblyIntegrationTests
{
    [Test, NotInParallel]
    [Arguments("watch", true)]
    [Arguments("explicit", false)]
    [Arguments("reregister", true)]
    [Arguments("cancel", false)]
    public Task IndependentSchemaCanRollOutAfterLocalProxyRemoval(string path, bool promote)
        => CheckSchemaHandoffAsync(path, promote, limitPartner: false);

    [Test, NotInParallel]
    [Arguments("handoff")]
    [Arguments("cancel")]
    [Arguments("rebind")]
    [Arguments("late-view")]
    public Task IndependentPrimarySurvivesProxyRemovalAfterThePartnerGrantWasFull(string path)
        => CheckSchemaHandoffAsync(path, promote: true, limitPartner: true);

    private static async Task CheckSchemaHandoffAsync(string path, bool promote, bool limitPartner)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = guard.Token;
        var budget = TimeSpan.FromSeconds(5);
        using var original = PluginBundle.Load("handoff-source");
        using var next = PluginBundle.Load("handoff-additive", replacement: true);
        const string serviceName = "SharpLink.DynamicPlugin.RetiredConnectionService";
        original.InvokeServiceStatic(serviceName, "ReleaseDispose");
        next.InvokeServiceStatic(serviceName, "ReleaseDispose");
        next.ServiceAssembly.GetType(serviceName, true)!.GetProperty("TouchOffset")!.SetValue(null, 80);
        Ensure(SharpLinkAssemblyManifestLoader.TryLoad(typeof(IShutdownCleanupProbe).Assembly, out var host).Succeeded,
            "static host");
        Ensure(SharpLinkAssemblyManifestLoader.TryLoad(original.ContractAssembly, out var source).Succeeded,
            "original declaration");
        var contract = source!.Contracts.Single(c => c.ContractType.FullName == PublishedPluginContract);
        var id = contract.ContractId;
        var baseline = new FixedGeneratedManifestSource([host!]);
        await using var provider = new ServiceCollection().AddSingleton(TimeProvider.System).BuildServiceProvider();
        var builder = NewNStudyServer(baseline, provider);
        // Two slots require releasing the obsolete proxy first. Three permit
        // the typed candidate but leave no room for its independent partner.
        builder.UseProtocol(options => options.MaxMethodRoutesPerConnection = limitPartner ? 3 : path == "reregister" ? 4 : 2);
        builder.UseTcp(0, IPAddress.Loopback);
        builder.EnableSchemaIntrospection(options =>
        {
            options.Allow(id);
            options.Authorize = static identity => identity.Subject == "n-validation";
        });
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = (SharpLinkServer)builder.Build();
        RegisterSchemaPlugin(server, original);
        Ensure(server.RegisterAssembly(next.ContractAssembly).Succeeded, "additive contract");
        var owner = GetDynamicModule(server, next.ContractAssembly).Manifest.RpcAssemblyHash;
        await server.StartAsync(ct);
        await using var client = NewNStudyClient(baseline, port, null);
        Ensure(client.RegisterAssembly(original.ContractAssembly).Succeeded, "dynamic local proxy");
        await client.ConnectAsync(ct);
        client.DisableRetry().RequirePublished();
        await CreatePreparedGeneratedProxy(client, contract.ContractType).PrepareAsync(ct);
        var session = NStudyClientSession(client);
        var typed = session.CapturePreparedRoute(id);
        var document = await client.GetSchemaAsync(id, ct);
        if (limitPartner)
        {
            await CheckPartialRolloutAsync(path, server, client, original, next, document, owner, ct);
            return;
        }
        var view = SharpLinkDynamicClient.Create(client, document);
        await view.PrepareAsync(budget, ct);
        var schema = session.CapturePreparedRoute(id, schema: true);
        Ensure(typed.Token != schema.Token && typed.Target == schema.Target &&
               document.Entry.AssemblyHash != owner && await ReadSchemaTouchAsync(view, ct) == 41,
            "independent original grants and distinct server revisions");
        Ensure((await client.UnregisterAssemblyAsync(original.ContractAssembly, budget, ct)).ReferencesReleased &&
               session.HasPreparedBinding(id, typed.Token) && await ReadSchemaTouchAsync(view, ct) == 41,
            "removing the proxy leaves the scalar receipt and usable view");

        var split = new SharpLinkWeightedGenerationRouter();
        if (path == "watch")
            client.WatchCanary(id, split);
        else
            Ensure(!await client.PrepareCanaryAsync(id, split, ct) && typed.IsOpenOn(session),
                "no new target leaves the old receipt alone");
        Ensure((await server.StageCanaryAsync(original.ServiceAssembly, next.ServiceAssembly)).Succeeded, "stage R2");
        await client.WaitForRemoteContractAsync(id, owner, document.Entry.AssemblyHash, ct);

        if (path == "reregister")
        {
            Ensure(client.RegisterAssembly(original.ContractAssembly).Succeeded, "register the same fingerprint again");
            Ensure(await client.PrepareCanaryAsync(id, split, ct) && typed.Candidate is not null &&
                   schema.Candidate is not null, "a registered proxy retains control of both grants");
            split.CanaryWeightPercent = 100;
            Ensure(await ReadSchemaTouchAsync(view, ct) == 41, "independent partner stays on its own primary");
            Ensure((await client.UnregisterAssemblyAsync(original.ContractAssembly, budget, ct)).ReferencesReleased &&
                   !await client.PrepareCanaryAsync(id, split, ct) && typed.Candidate is not null &&
                   await client.DiscardCanaryAsync(id, ct), "an existing pair requires an explicit decision");
            split.RollbackToPrimary();
        }
        if (path == "cancel")
        {
            using var caller = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Ensure(typed.TryEnter(session), "pause the retiring publisher");
            var preparing = client.PrepareCanaryAsync(id, split, caller.Token).AsTask();
            try
            {
                await WaitForNStudyAsync(() => !typed.IsOpenOn(session) || preparing.IsCompleted, ct);
                Ensure(!preparing.IsCompleted && !typed.IsOpenOn(session), "handoff waits for the old append");
                caller.Cancel();
            }
            finally { typed.Leave(); }
            await ExpectNStudyCallerCancellation(preparing, caller.Token, ct);
            Ensure(schema.Candidate is null && schema.IsOpenOn(session) && session.PreparedBindingCount == 1,
                "cancellation leaves exactly the independent grant");
        }

        if (path == "watch")
            await WaitForNStudyAsync(() => schema.Candidate is not null, ct);
        else
            Ensure(await client.PrepareCanaryAsync(id, split, ct), "bind the discovered declaration");
        var candidate = schema.Candidate!;
        Ensure(!typed.IsOpenOn(session) && typed.Generation.Watcher is null &&
               candidate.Hash == document.Entry.AssemblyHash && candidate.CanaryOwner == owner &&
               candidate.Acknowledgement.Routes!.Length == 1 && session.PreparedBindingCount == 1 &&
               await ReadSchemaTouchAsync(view, ct) == 41, "only the authorized schema subset owns the rollout");
        split.CanaryWeightPercent = 100;
        Ensure(await ReadSchemaTouchAsync(view, ct) == 81, "the independent view now follows the policy");
        split.RollbackToPrimary();
        Ensure(await ReadSchemaTouchAsync(view, ct) == 41, "rollback to the original grant");
        Ensure(promote ? await client.PromoteCanaryAsync(id, ct) : await client.DiscardCanaryAsync(id, ct),
            "finish the schema pair");
        Ensure(ReferenceEquals(session, NStudyClientSession(client)) &&
               ReferenceEquals(session.CapturePreparedRoute(id, schema: true), promote ? candidate : schema) &&
               await ReadSchemaTouchAsync(view, ct) == (promote ? 81 : 41), "retain the selected grant on the same TCP session");
        await ExpectStaleDocumentAsync(SharpLinkDynamicClient.Create(client, document), ct);
    }

    private static async Task CheckPartialRolloutAsync(string path, SharpLinkServer server, SharpLinkClient client,
        PluginBundle original, PluginBundle next, SharpLinkSchemaDocument document, RpcHash128 owner, CancellationToken ct)
    {
        var budget = TimeSpan.FromSeconds(5);
        var id = document.Entry.ContractId;
        var session = NStudyClientSession(client);
        var typed = session.CapturePreparedRoute(id);
        var view = SharpLinkDynamicClient.Create(client, document);
        var split = new SharpLinkWeightedGenerationRouter(100);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (path == "late-view")
            server.ContractManifestPublishBarrierForTesting = () => resume.Task;
        try
        {
            if (path != "late-view")
                await view.PrepareAsync(budget, ct);
            Ensure((await server.StageCanaryAsync(original.ServiceAssembly, next.ServiceAssembly)).Succeeded &&
                   await client.PrepareCanaryAsync(id, split, ct), "only the typed R2 grant fits");
            if (path == "late-view")
                await view.PrepareAsync(budget, ct);
        }
        finally
        {
            resume.TrySetResult();
            server.ContractManifestPublishBarrierForTesting = null;
        }

        await client.WaitForRemoteContractAsync(id, owner, document.Entry.AssemblyHash, ct);
        var schema = session.CapturePreparedRoute(id, schema: true);
        Ensure(typed.Candidate is not null && schema.Candidate is null &&
               !await client.PromoteCanaryAsync(id, ct) && await client.DiscardCanaryAsync(id, ct) &&
               await ReadSchemaTouchAsync(view, ct) == 41, "the independent view retained only R1 after discard");
        Ensure((await client.UnregisterAssemblyAsync(original.ContractAssembly, budget, ct)).ReferencesReleased,
            "remove the typed proxy while the server advertises R2");

        if (path == "rebind")
        {
            Ensure(client.RegisterAssembly(original.ContractAssembly).Succeeded, "register the same declaration again");
            await CreatePreparedGeneratedProxy(client, original.GetContractType(PublishedPluginContract)).PrepareAsync(ct);
            Ensure(!typed.IsOpenOn(session) && session.CapturePreparedRoute(id).Target == schema.Target &&
                   await ReadSchemaTouchAsync(view, ct) == 41, "ordinary proxy replacement preserves the original view");
        }
        else
        {
            using var caller = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Ensure(typed.TryEnter(session), "pause the handoff before the independent candidate Bind");
            var preparing = client.PrepareCanaryAsync(id, split, caller.Token).AsTask();
            try
            {
                await WaitForNStudyAsync(() => !typed.IsOpenOn(session) || preparing.IsCompleted, ct);
                Ensure(!preparing.IsCompleted && schema.Candidate is null &&
                       await ReadSchemaTouchAsync(view, ct) == 41, "R1 is callable while the typed receipt drains");
                await ExpectStaleDocumentAsync(SharpLinkDynamicClient.Create(client, document), ct);
                if (path == "cancel")
                    caller.Cancel();
            }
            finally { typed.Leave(); }

            if (path == "cancel")
            {
                await ExpectNStudyCallerCancellation(preparing, caller.Token, ct);
                Ensure(schema.Candidate is null && await ReadSchemaTouchAsync(view, ct) == 41,
                    "the original grant survives cancellation without a candidate");
            }
            else
                Ensure(await preparing.WaitAsync(ct) && schema.Candidate?.CanaryOwner == owner &&
                       await ReadSchemaTouchAsync(view, ct) == 81, "only a verified independent Bind switches to R2");
        }
        Ensure(ReferenceEquals(session, NStudyClientSession(client)), "the original TCP connection survives");
        await ExpectStaleDocumentAsync(SharpLinkDynamicClient.Create(client, document), ct);
        if (path == "cancel")
        {
            Ensure((await server.UnregisterAssemblyAsync(original.ServiceAssembly, budget, ct)).ReferencesReleased,
                "withdraw the original service with no independent candidate");
            await WaitForNStudyAsync(() => !schema.IsOpenOn(session), ct);
            await ExpectStaleDocumentAsync(view, ct);
        }
    }
}
