using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using SharpLink.DynamicClient;
using SharpLink.Interop.JsonRpc;

namespace SharpLink.IntegrationTests;

public sealed partial class RuntimeAssemblyIntegrationTests
{
    [Test, NotInParallel]
    [Arguments(true)]
    [Arguments(false)]
    public async Task AdditiveSchemaCanaryUsesTheOriginalDeclarationOnlyOnItsPreparedConnection(bool watch)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = guard.Token;
        var budget = TimeSpan.FromSeconds(5);
        using var original = PluginBundle.Load("schema-source");
        using var next = PluginBundle.Load("schema-additive", replacement: true);
        const string serviceName = "SharpLink.DynamicPlugin.RetiredConnectionService";
        original.InvokeServiceStatic(serviceName, "ReleaseDispose");
        next.InvokeServiceStatic(serviceName, "ReleaseDispose");
        next.ServiceAssembly.GetType(serviceName, true)!.GetProperty("TouchOffset")!.SetValue(null, 80);
        Ensure(SharpLinkAssemblyManifestLoader.TryLoad(typeof(IShutdownCleanupProbe).Assembly, out var host).Succeeded,
            "static host");
        Ensure(SharpLinkAssemblyManifestLoader.TryLoad(original.ContractAssembly, out var source).Succeeded,
            "original declaration");
        var id = source!.Contracts.Single(c => c.ContractType.FullName == PublishedPluginContract).ContractId;
        await using var provider = new ServiceCollection().AddSingleton(TimeProvider.System).BuildServiceProvider();
        var builder = NewNStudyServer(new FixedGeneratedManifestSource([host!]), provider);
        var sender = new NStudyHeldCompression();
        builder.UseRuntime(options => options.Compression.Providers.Add(new NStudyCountingCompression()));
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
        await using var client = NewSchemaCanaryClient(port, sender);
        await client.ConnectAsync(ct);
        client.DisableRetry().RequirePublished();
        var document = await client.GetSchemaAsync(id, ct);
        var api = SharpLinkDynamicClient.Create(client, document);
        await api.PrepareAsync(budget, ct);
        var session = NStudyClientSession(client);
        var route = session.CapturePreparedRoute(id, schema: true);
        var weight = new SharpLinkWeightedGenerationRouter();
        Ensure(await ReadSchemaTouchAsync(api, ct) == 41, "initial R1 result");

        // Automatic discovery follows the published owner. The canary client
        // keeps the old declaration on a separate physical connection.
        await using var gatewayClient = NewSchemaCanaryClient(port);
        await gatewayClient.ConnectAsync(ct);
        await using var gateway = new JsonRpcBridgeDispatcher(new JsonRpcBridgeOptions
        {
            EnableSchemaIntrospection = true
        });
        await gateway.MountSchemasAsync(gatewayClient, [PublishedPluginContract], ct);
        await ExpectMountedAsync("TouchAsync", 42);
        if (watch)
            client.WatchCanary(id, weight);
        var registration = server.RegisterAssembly(next.ContractAssembly);
        Ensure(registration.Succeeded, $"compatible second contract module: {registration.Error}");
        var owner = GetDynamicModule(server, next.ContractAssembly).Manifest.RpcAssemblyHash;
        Ensure(owner != document.Entry.AssemblyHash, "independent generated fingerprints");
        var staged = await server.StageCanaryAsync(original.ServiceAssembly, next.ServiceAssembly);
        Ensure(staged.Succeeded, $"real method addition: {staged.Error}");
        await client.WaitForRemoteContractAsync(id, owner, document.Entry.AssemblyHash, ct);
        if (watch)
        {
            Ensure(await ReadSchemaTouchAsync(api, ct) == 41, "R1 remains callable during watched preparation");
            await WaitForNStudyAsync(() => route.Candidate is not null, ct);
        }
        else
        {
            await ExpectStaleDocumentAsync(api, ct);
            Ensure(await client.PrepareCanaryAsync(id, weight, ct), "explicit additive bind");
        }
        var newer = route.Candidate!;
        Ensure(newer.CanaryOwner == owner && newer.Hash == document.Entry.AssemblyHash &&
               newer.Acknowledgement.Routes!.Length == 1, "old view negotiated only TouchAsync");
        weight.CanaryWeightPercent = 100;
        Ensure(await ReadSchemaTouchAsync(api, ct) == 81, "generated signature accepted by R2");
        weight.RollbackToPrimary();
        Ensure(await ReadSchemaTouchAsync(api, ct) == 41, "old document still works on the original R1 grant");
        await gatewayClient.WaitForRemoteContractAsync(id, owner, document.Entry.AssemblyHash, ct);
        await ExpectMountedAsync("AddedAsync", 92, refreshing: true);
        await ExpectMountedAsync("TouchAsync", 82);
        Ensure(await ReadSchemaTouchAsync(api, ct) == 41,
            "following the new catalog must not change the rolled-back canary grant");

        await using var fresh = NewSchemaCanaryClient(port);
        await fresh.ConnectAsync(ct);
        await ExpectStaleDocumentAsync(SharpLinkDynamicClient.Create(fresh, document), ct);
        Ensure(NStudyClientSession(fresh).ContractBindOperationForDiagnostics == 0,
            "a new connection cannot inherit authorization from the old one");
        var full = await SharpLinkDynamicClient.CreateAsync(fresh, id, ct);
        var added = await full.InvokeAsync("AddedAsync", "[1]"u8.ToArray(), cancellationToken: ct);
        Ensure(added.AsSpan().SequenceEqual("91"u8) && await ReadSchemaTouchAsync(api, ct) == 41,
            "new connection uses the new method while the existing connection stays on R1");
        Ensure(await client.PromoteCanaryAsync(id, ct) && await ReadSchemaTouchAsync(api, ct) == 81,
            "the promoted grant retains the negotiated subset");
        var upgraded = await SharpLinkDynamicClient.CreateAsync(client, id, ct);
        client.UpdateRequestCompressionPolicy(new SharpLinkCompressionSendPolicy
        {
            MinimumPayloadBytes = 1,
            MinimumSavingsBytes = 8,
            MinimumSavingsRatio = 0.05
        }).RequirePublished();
        var selected = Task.Run(() => ReadSchemaTouchAsync(api, ct), ct);
        try
        {
            await sender.Entered.Task.WaitAsync(ct);
            await upgraded.PrepareAsync(budget, ct);
            var complete = session.CapturePreparedRoute(id, schema: true);
            Ensure(!newer.IsOpenOn(session) && complete.Target == newer.Target && complete.Token != newer.Token &&
                   complete.Acknowledgement.Routes!.Length == 2 && !selected.IsCompleted,
                "rediscovery replaces the subset without waiting for an unpublished request");
        }
        finally { sender.Release(); }
        Ensure(await selected.WaitAsync(ct) == 81 && sender.Compressed == 1,
            "the original selection sends once using the same R2 service and signature");
        var result = await upgraded.InvokeAsync("AddedAsync", "[2]"u8.ToArray(), cancellationToken: ct);
        Ensure(result.AsSpan().SequenceEqual("92"u8) && ReferenceEquals(session, NStudyClientSession(client)),
            "fresh local discovery can now install the full R2 declaration on the same session");
        await ExpectStaleDocumentAsync(api, ct);

        async Task ExpectMountedAsync(string method, int expected, bool refreshing = false)
        {
            var message = Encoding.UTF8.GetBytes(MountedTouch.Replace("TouchAsync", method, StringComparison.Ordinal));
            while (true)
            {
                var reply = await gateway.HandleMessageAsync(message, ct);
                using var response = JsonDocument.Parse(reply!);
                if (refreshing && response.RootElement.TryGetProperty("error", out var error) &&
                    error.GetProperty("code").GetInt32() == -32601)
                {
                    await Task.Delay(10, ct);
                    continue;
                }
                Ensure(response.RootElement.TryGetProperty("result", out var value) && value.GetInt32() == expected,
                    $"unexpected mounted {method} response {response.RootElement}");
                return;
            }
        }
    }

    private static async Task ExpectStaleDocumentAsync(SharpLinkDynamicClient api, CancellationToken ct)
    {
        try
        {
            _ = await ReadSchemaTouchAsync(api, ct);
            throw new InvalidOperationException("A stale document without a pinned compatible grant was admitted.");
        }
        catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.FailedPrecondition) { }
    }
}
