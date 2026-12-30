using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using SharpLink.DynamicClient;
using SharpLink.DynamicClient.Emit;

namespace SharpLink.IntegrationTests;

public sealed partial class RuntimeAssemblyIntegrationTests
{
    [Test, NotInParallel]
    [Arguments("shared", false)]
    [Arguments("shared", true)]
    [Arguments("session", false)]
    [Arguments("session", true)]
    [Arguments("same", false)]
    public async Task SchemaBindMustNotInstallAnAliasBehindAPausedCatalog(string mode, bool emit)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = guard.Token;
        var timeout = TimeSpan.FromSeconds(5);
        using var r0 = new CanarySchemaAssembly("SharpLink.CanarySchemaPrimary");
        using var r1 = new CanarySchemaAssembly("SharpLink.CanarySchemaAlias");
        using var r2 = new CanarySchemaAssembly("SharpLink.CanarySchemaPrimary");
        var id = r0.Manifest.Contracts.Single().ContractId;
        var a = r0.Manifest.RpcAssemblyHash;
        Ensure(a == r2.Manifest.RpcAssemblyHash && a != r1.Manifest.RpcAssemblyHash, "A -> B -> A");
        await using var provider = new ServiceCollection().AddSingleton(TimeProvider.System).BuildServiceProvider();
        var builder = NewSchemaEvolutionServer(provider);
        builder.EnableSchemaIntrospection(options =>
        {
            options.Allow(id);
            options.Authorize = static identity => identity.Subject == "n-validation";
        });
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = (SharpLinkServer)builder.Build();
        Ensure(server.RegisterAssembly(r0.Assembly).Succeeded, "register A");
        await server.StartAsync(ct);
        var original = server.ReadVersionTarget(r0.Assembly, id);
        var sends = new NStudyOutboundProbe();
        await using var client = NewNStudyClient(FixedGeneratedManifestSource.Empty, port, null,
            decorateTransport: transport => new NStudyFenceTransportFactory(transport, sends));
        await client.ConnectAsync(ct);
        client.DisableRetry().RequirePublished();
        var session = NStudyClientSession(client);
        var before = client.GetRemoteManifestGenerationForDiagnostics(session);
        var document = await client.GetSchemaAsync(id, ct);
        var old = SharpLinkDynamicClient.Create(client, document);
        var rejected = false;
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.ContractManifestPublishBarrierForTesting = () =>
        {
            paused.TrySetResult();
            return resume.Task;
        };
        try
        {
            if (mode == "same")
                Ensure((await server.StageCanaryAsync(r0.Assembly, r2.Assembly)).Succeeded, "two live A owners");
            else
            {
                Ensure((await server.StageCanaryAsync(r0.Assembly, r1.Assembly)).Succeeded, "stage B");
                await paused.Task.WaitAsync(ct);
                Ensure((await server.UnregisterAssemblyAsync(r0.Assembly, timeout, ct)).ReferencesReleased, "retire A");
                var alias = server.ReadVersionTarget(r1.Assembly, id);
                Ensure(client.GetRemoteManifestGenerationForDiagnostics(session) == before, "B is still hidden");
                if (mode == "session")
                {
                    // Address B directly to seed a legacy alias without a live preparation.
                    // The exact registration proves the generation, not the declared hash.
                    var grant = await session.PrepareContractBindingAsync(new ContractBind(id, a, alias), ct, schema: true);
                    Ensure(grant.Status == ContractBindStatus.Bound && grant.Target == alias &&
                           session.FindSchemaRoute(id, a)?.CanaryOwner.IsEmpty == true, "old fixed bind retains A on B");
                }
                else
                {
                    try { await old.PrepareAsync(timeout, ct); }
                    catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.FailedPrecondition)
                    {
                        rejected = true;
                        Ensure(session.FindSchemaRoute(id, a) is null, "no alias grant published on rejection");
                    }
                }
                Ensure((await server.StageCanaryAsync(r1.Assembly, r2.Assembly)).Succeeded, "stage returning A");
            }
        }
        finally
        {
            server.ContractManifestPublishBarrierForTesting = null;
            resume.TrySetResult();
        }

        await WaitForNStudyAsync(() => client.GetRemoteManifestGenerationForDiagnostics(session) > before, ct);
        var fresh = await SharpLinkDynamicClient.CreateAsync(client, id, ct);
        sends.StartRecording();
        await fresh.PrepareAsync(timeout, ct);
        var expected = mode == "same" ? original : server.ReadVersionTarget(r2.Assembly, id);
        using var compiled = emit ? new SharpLinkEmitClient(fresh) : null;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (compiled is not null)
            {
                var request = fresh.Schema.Methods.Single().RequestTypeIndex;
                var row = fresh.Schema.Types[request].Fields!.Single().TypeIndex;
                var args = compiled.Create(request, compiled.Create(row, "caller"));
                var result = await compiled.InvokeAsync("ConvertAsync", args, cancellationToken: ct);
                Ensure(result is ITuple { Length: 1 } tuple && tuple[0] is null, "Emit reached A, not the inherited alias B");
            }
            else
            {
                using var json = JsonDocument.Parse(await fresh.InvokeAsync("ConvertAsync",
                    """[{"Name":"caller"}]"""u8.ToArray(), cancellationToken: ct));
                Ensure(json.RootElement.GetProperty("Name").ValueKind == JsonValueKind.Null, "dynamic view reached A");
            }
        }
        Ensure(mode != "shared" || rejected, "stale preparation failed before any request");
        await old.PrepareAsync(timeout, ct);
        Ensure(ReferenceEquals(session, NStudyClientSession(client)) && session.FindSchemaRoute(id, a)?.Target == expected &&
               sends.Flushed.Count(frame => frame.Header.Type == ContractBindingWire.Bind) == 1 &&
               !sends.Flushed.Any(frame => frame.Header.Type == ContractBindingWire.InventoryQuery),
            "both views use one fixed bind on the correct physical session");
    }
}
