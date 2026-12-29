using Microsoft.Extensions.DependencyInjection;
using SharpLink.DynamicClient;

namespace SharpLink.IntegrationTests;

public sealed partial class RuntimeAssemblyIntegrationTests
{
    [Test, NotInParallel]
    [Arguments("keep")]
    [Arguments("stop")]
    [Arguments("replace")]
    public async Task WatchedSubsetAfterWithdrawalCanUpgradeToTheCompleteSchema(string decision)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = guard.Token;
        var budget = TimeSpan.FromSeconds(5);
        using var original = PluginBundle.Load("watch-subset");
        using var next = PluginBundle.Load("watch-complete", replacement: true);
        const string service = "SharpLink.DynamicPlugin.RetiredConnectionService";
        original.InvokeServiceStatic(service, "ReleaseDispose");
        next.InvokeServiceStatic(service, "ReleaseDispose");
        next.ServiceAssembly.GetType(service, true)!.GetProperty("TouchOffset")!.SetValue(null, 80);
        Ensure(SharpLinkAssemblyManifestLoader.TryLoad(typeof(IShutdownCleanupProbe).Assembly, out var host).Succeeded,
            "generated static host");
        Ensure(SharpLinkAssemblyManifestLoader.TryLoad(original.ContractAssembly, out var source).Succeeded,
            "original contract");
        var id = source!.Contracts.Single(c => c.ContractType.FullName == PublishedPluginContract).ContractId;
        await using var provider = new ServiceCollection().AddSingleton(TimeProvider.System).BuildServiceProvider();
        var builder = NewNStudyServer(new FixedGeneratedManifestSource([host!]), provider);
        var responses = new NStudyOutboundProbe(frame => frame.Header.Type == ContractBindingWire.BindAck);
        builder.UseTransport(new NStudyFenceListener(new SocketServerTransportListener(
            new IPEndPoint(IPAddress.Loopback, 0)), responses));
        builder.EnableSchemaIntrospection(options =>
        {
            options.Allow(id);
            options.Authorize = static identity => identity.Subject == "n-validation";
        });
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = (SharpLinkServer)builder.Build();
        RegisterSchemaPlugin(server, original);
        await server.StartAsync(ct);
        await using var client = NewSchemaCanaryClient(port);
        await client.ConnectAsync(ct);
        var old = await SharpLinkDynamicClient.CreateAsync(client, id, ct);
        await old.PrepareAsync(budget, ct);
        var session = NStudyClientSession(client);
        var initial = session.CapturePreparedRoute(id, schema: true);
        Ensure(server.RegisterAssembly(next.ContractAssembly).Succeeded, "register additive declaration");
        var manifest = GetDynamicModule(server, next.ContractAssembly).Manifest;
        var owner = manifest.RpcAssemblyHash;
        var weight = new SharpLinkWeightedGenerationRouter();
        client.WatchCanary(id, weight);
        Ensure((await server.StageCanaryAsync(original.ServiceAssembly, next.ServiceAssembly)).Succeeded,
            "stage R2 with a new method");
        await client.WaitForRemoteContractAsync(id, owner, initial.Hash, ct);
        await WaitForNStudyAsync(() => initial.Candidate is not null, ct);
        var subset = initial.Candidate!;
        var full = await SharpLinkDynamicClient.CreateAsync(client, id, ct);
        Ensure((await server.UnregisterAssemblyAsync(original.ServiceAssembly, budget, ct)).ReferencesReleased,
            "withdraw R1 before explicit promotion");
        await WaitForNStudyAsync(() => ReferenceEquals(session.FindSchemaRoute(id, initial.Hash), subset), ct);
        Ensure(subset.Acknowledgement.Routes!.Length == 1 && await ReadSchemaTouchAsync(old, ct) == 81,
            "automatic takeover retains only the verified R2 subset");

        var contract = manifest.Contracts.Single(c => c.ContractId == id);
        var incomplete = client.CreateSchemaChannel(contract.ContractName, id, owner,
            contract.Methods.Where(method => method.Name == "AddedAsync").ToArray());
        var operations = session.ContractBindOperationForDiagnostics;
        try
        {
            await incomplete.PrepareAsync(budget, ct);
            throw new InvalidOperationException("An incomplete declaration replaced the live subset.");
        }
        catch (SharpLinkException ex) when (ex.Code == SharpLinkErrorCode.FailedPrecondition) { }
        Ensure(session.ContractBindOperationForDiagnostics == operations && await ReadSchemaTouchAsync(old, ct) == 81,
            "reject the missing signature before sending an upgrade");

        var policy = decision switch
        {
            "stop" => null,
            "replace" => new SharpLinkWeightedGenerationRouter(100),
            _ => weight
        };
        responses.StartRecording();
        var expanding = full.PrepareAsync(budget, ct).AsTask();
        try
        {
            await responses.FlushEntered.Task.WaitAsync(ct);
            if (decision != "keep")
                client.WatchCanary(id, policy);
            Ensure(ReferenceEquals(session.FindSchemaRoute(id, initial.Hash), subset) && subset.IsOpenOn(session),
                "preserve the subset until the complete binding is verified");
        }
        finally { responses.Release(); }
        await expanding.WaitAsync(ct);
        var complete = session.CapturePreparedRoute(id, schema: true);
        Ensure(complete.Target == subset.Target && complete.Hash == owner && complete.Token != subset.Token &&
               complete.Acknowledgement.Routes!.Length == 2 && !subset.IsOpenOn(session) &&
               ReferenceEquals(complete.Generation.Watcher?.Router, policy), "transfer the current policy only");
        var added = await full.InvokeAsync("AddedAsync", "[1]"u8.ToArray(), cancellationToken: ct);
        Ensure(added.AsSpan().SequenceEqual("91"u8), "new method is callable after automatic takeover");
        await ExpectStaleDocumentAsync(old, ct);

        var context = new SharedContractServiceLoadContext(next.ContractAssembly);
        try
        {
            var third = context.LoadFromAssemblyPath(next.ServiceAssembly.Location);
            var implementation = third.GetType(service, true)!;
            implementation.GetMethod("ReleaseDispose")!.Invoke(null, null);
            implementation.GetProperty("TouchOffset")!.SetValue(null, 120);
            Ensure((await server.StageCanaryAsync(next.ServiceAssembly, third)).Succeeded, "publish R3");
            if (policy is not null)
            {
                await WaitForNStudyAsync(() => complete.Candidate is not null, ct);
                Ensure(complete.Candidate!.Acknowledgement.Routes!.Length == 2, "R3 validates both methods");
            }
            Ensure(await ReadSchemaTouchAsync(full, ct) == (decision == "replace" ? 121 : 81) &&
                   ReferenceEquals(session, NStudyClientSession(client)), "R3 uses the retained decision");
            Ensure((await server.UnregisterAssemblyAsync(third, budget, ct)).ReferencesReleased, "retire R3");
        }
        finally { context.Unload(); }
    }
}
