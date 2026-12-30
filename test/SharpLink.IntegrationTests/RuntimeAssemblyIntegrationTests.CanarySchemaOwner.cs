using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using SharpLink.DynamicClient;
using SharpLink.DynamicClient.Emit;

namespace SharpLink.IntegrationTests;

public sealed partial class RuntimeAssemblyIntegrationTests
{
    [Test, NotInParallel]
    [Arguments("handshake", false)]
    [Arguments("handshake", true)]
    [Arguments("explicit", false)]
    [Arguments("explicit", true)]
    [Arguments("schema", false)]
    [Arguments("schema", true)]
    public async Task NewSchemaMustNotBorrowACompatibleStaticProxyOnTheOldTarget(string mode, bool emit)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = guard.Token;
        using var original = new CanarySchemaAssembly("SharpLink.CanarySchemaPrimary");
        using var candidate = new CanarySchemaAssembly("SharpLink.CanarySchemaV2");
        var previous = original.Manifest.Contracts.Single();
        var id = previous.ContractId;
        var current = candidate.Manifest.Contracts.Single(c => c.ContractId == id);
        var oldHash = original.Manifest.RpcAssemblyHash;
        var newHash = candidate.Manifest.RpcAssemblyHash;
        Ensure(oldHash != newHash && current.Methods.Count == previous.Methods.Count &&
               ServiceRegistration.PreservesMethods(previous, current), "same native projection, different owner");
        await using var provider = new ServiceCollection().AddSingleton(TimeProvider.System).BuildServiceProvider();
        var builder = NewSchemaEvolutionServer(provider);
        builder.EnableSchemaIntrospection(options =>
        {
            options.Allow(id);
            options.Authorize = static identity => identity.Subject == "n-validation";
        });
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = (SharpLinkServer)builder.Build();
        var registered = server.RegisterAssembly(original.Assembly);
        Ensure(registered.Succeeded, $"register primary: {registered.Error}");
        await server.StartAsync(ct);
        var r1 = server.ReadVersionTarget(original.Assembly, id);
        var sends = new NStudyOutboundProbe();
        await using var client = NewNStudyClient(mode == "schema" ? FixedGeneratedManifestSource.Empty :
            new FixedGeneratedManifestSource([candidate.Manifest]), port, null, dialer =>
            {
                if (mode == "handshake")
                    typeof(SharpLinkClientBuilder).GetMethod(nameof(SharpLinkClientBuilder.RequireContract))!
                        .MakeGenericMethod(current.ContractType).Invoke(dialer, null);
            }, transport => new NStudyFenceTransportFactory(transport, sends));
        await client.ConnectAsync(ct);
        client.DisableRetry().RequirePublished();
        var session = NStudyClientSession(client);
        PreparedContractRoute? typed = null;
        if (mode != "schema")
        {
            await (ValueTask)typeof(RuntimeAssemblyIntegrationTests)
                .GetMethod(nameof(PrepareStaticSchemaProxyAsync), BindingFlags.Static | BindingFlags.NonPublic)!
                .MakeGenericMethod(current.ContractType).Invoke(null, [client, ct])!;
            typed = session.CapturePreparedRoute(id);
            Ensure(typed.Hash == newHash && typed.Target == r1 && typed.FromHandshake == (mode == "handshake"),
                "the echoed declaration identifies R2 but the generated proxy really uses R1");
        }

        var staged = await server.StageCanaryAsync(original.Assembly, candidate.Assembly);
        Ensure(staged.Succeeded, $"directional evolution remains safe for R1 callers: {staged.Error}");
        var r2 = server.ReadVersionTarget(candidate.Assembly, id);
        await client.WaitForRemoteContractAsync(id, newHash, oldHash, ct);
        var doc = await client.GetSchemaAsync(id, ct);
        var view = SharpLinkDynamicClient.Create(client, doc);
        await view.PrepareAsync(TimeSpan.FromSeconds(5), ct);
        using var compiled = emit ? new SharpLinkEmitClient(view) : null;
        async Task VerifyNewAsync()
        {
            if (compiled is not null)
            {
                var request = view.Schema.Methods.Single().RequestTypeIndex;
                var row = view.Schema.Types[request].Fields!.Single().TypeIndex;
                var args = compiled.Create(request, compiled.Create(row, "caller"));
                var result = await compiled.InvokeAsync("ConvertAsync", args, cancellationToken: ct);
                Ensure(result is ITuple { Length: 1 } tuple && tuple[0] is "R2", "Emit used its own target");
                return;
            }
            using var json = JsonDocument.Parse(await view.InvokeAsync("ConvertAsync",
                """[{"Name":"caller"}]"""u8.ToArray(), cancellationToken: ct));
            Ensure(json.RootElement.GetProperty("Name").GetString() == "R2", "the dynamic view reached R2");
        }
        await VerifyNewAsync();
        var operations = session.ContractBindOperationForDiagnostics;
        sends.StartRecording();
        await VerifyNewAsync();
        var second = SharpLinkDynamicClient.Create(client, doc);
        await second.PrepareAsync(TimeSpan.FromSeconds(5), ct);
        Ensure(!sends.Flushed.Any(frame => frame.Header.Type == ContractBindingWire.InventoryQuery),
            "no further inventory queries on either view of the same grant");
        Ensure(session.FindSchemaRoute(id, newHash)?.Target == r2 &&
               (typed is null || ReferenceEquals(typed, session.CapturePreparedRoute(id))) &&
               session.ContractBindOperationForDiagnostics == operations, "independent, reusable R2 grant");

        var rollback = await server.UnregisterAssemblyAsync(candidate.Assembly, TimeSpan.FromSeconds(5), ct);
        Ensure(rollback.ReferencesReleased, "withdraw R2");
        await client.WaitForRemoteContractAsync(id, oldHash, newHash, ct);
        await WaitForNStudyAsync(() => session.FindSchemaRoute(id, newHash) is null, ct);
        try
        {
            await VerifyNewAsync();
            throw new InvalidOperationException("R2 view survived rollback to a nullable R1.");
        }
        catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.FailedPrecondition) { }
        Ensure(session.ContractBindOperationForDiagnostics == operations &&
               ReferenceEquals(session, NStudyClientSession(client)) &&
               (typed is null || ReferenceEquals(typed, session.CapturePreparedRoute(id))),
            "no R2 rebinding against the restored catalog and no displacement of the R1 proxy");
        var restored = await SharpLinkDynamicClient.CreateAsync(client, id, ct);
        using var response = JsonDocument.Parse(await restored.InvokeAsync("ConvertAsync",
            """[{"Name":"caller"}]"""u8.ToArray(), cancellationToken: ct));
        Ensure(response.RootElement.GetProperty("Name").ValueKind == JsonValueKind.Null, "R1 null is valid again");
    }

    private static ValueTask PrepareStaticSchemaProxyAsync<T>(ISharpLinkClient client, CancellationToken ct)
        where T : IService => client.CreateProxy<T>().PrepareAsync(TimeSpan.FromSeconds(5), ct);
}
