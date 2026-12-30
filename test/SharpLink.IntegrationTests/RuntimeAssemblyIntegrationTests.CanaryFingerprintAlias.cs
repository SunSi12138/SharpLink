using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using SharpLink.DynamicClient;
using SharpLink.DynamicClient.Emit;

namespace SharpLink.IntegrationTests;

public sealed partial class RuntimeAssemblyIntegrationTests
{
    [Test, NotInParallel]
    [Arguments("fresh", false)]
    [Arguments("fresh", true)]
    [Arguments("proxy", false)]
    [Arguments("proxy", true)]
    [Arguments("promoted", false)]
    [Arguments("promoted", true)]
    [Arguments("routing", false)]
    public async Task CanaryFingerprintAliasMustNotShadowARealOwner(string mode, bool emit)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = guard.Token;
        var timeout = TimeSpan.FromSeconds(5);
        using var r0 = new CanarySchemaAssembly("SharpLink.CanarySchemaPrimary");
        using var r1 = new CanarySchemaAssembly("SharpLink.CanarySchemaAlias");
        using var r2 = new CanarySchemaAssembly("SharpLink.CanarySchemaPrimary");
        var declaration = r0.Manifest.Contracts.Single();
        var id = declaration.ContractId;
        var a = r0.Manifest.RpcAssemblyHash;
        var b = r1.Manifest.RpcAssemblyHash;
        Ensure(a != b && r2.Manifest.RpcAssemblyHash == a && ServiceRegistration.PreservesMethods(
            declaration, r1.Manifest.Contracts.Single(c => c.ContractId == id)), "A -> B -> A with unchanged methods");
        await using var provider = new ServiceCollection().AddSingleton(TimeProvider.System).BuildServiceProvider();
        var builder = NewSchemaEvolutionServer(provider);
        builder.EnableSchemaIntrospection(options =>
        {
            options.Allow(id);
            options.Authorize = static identity => identity.Subject == "n-validation";
        });
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = (SharpLinkServer)builder.Build();
        Ensure(server.RegisterAssembly(r0.Assembly).Succeeded, "register initial A");
        await server.StartAsync(ct);
        await using var client = mode == "proxy"
            ? NewNStudyClient(new FixedGeneratedManifestSource([r2.Manifest]), port, null)
            : NewSchemaCanaryClient(port);
        await client.ConnectAsync(ct);
        client.DisableRetry().RequirePublished();
        var session = NStudyClientSession(client);
        var router = new SharpLinkWeightedGenerationRouter(0);
        SharpLinkDynamicClient? prior = null;
        if (mode == "promoted")
        {
            prior = await SharpLinkDynamicClient.CreateAsync(client, id, ct);
            await prior.PrepareAsync(timeout, ct);
            Ensure(await ReadAsync(prior) is null, "the original A returned null");
        }

        var first = await server.StageCanaryAsync(r0.Assembly, r1.Assembly);
        Ensure(first.Succeeded, $"stage B: {first.Error}");
        await client.WaitForRemoteContractAsync(id, b, a, ct);
        var primary = server.ReadVersionTarget(r1.Assembly, id);
        if (prior is not null)
            Ensure(await client.PrepareCanaryAsync(id, router, ct) && await client.PromoteCanaryAsync(id, ct),
                "promote the original view to B");
        Ensure((await server.UnregisterAssemblyAsync(r0.Assembly, timeout, ct)).ReferencesReleased, "retire R0");
        PreparedContractRoute? typed = null;
        if (mode == "proxy")
        {
            await (ValueTask)typeof(RuntimeAssemblyIntegrationTests)
                .GetMethod(nameof(PrepareStaticSchemaProxyAsync), BindingFlags.Static | BindingFlags.NonPublic)!
                .MakeGenericMethod(r2.Manifest.Contracts.Single().ContractType).Invoke(null, [client, ct])!;
            typed = session.CapturePreparedRoute(id);
            Ensure(typed.Target == primary && typed.Hash == a, "A proxy prepared against B");
        }

        var second = await server.StageCanaryAsync(r1.Assembly, r2.Assembly);
        Ensure(second.Succeeded, $"stage returning A: {second.Error}");
        await client.WaitForRemoteContractAsync(id, a, b, ct);
        var candidate = server.ReadVersionTarget(r2.Assembly, id);
        if (mode == "routing")
        {
            var method = declaration.Methods.Single();
            var bind = new ContractBind(id, a, default);
            await CheckBindAsync(bind with { Expected = primary }, primary);
            await CheckBindAsync(bind with { Expected = candidate }, candidate);
            await CheckBindAsync(bind with { Methods = [new HandshakeMethod(method.MethodId, method.SignatureHash)] }, candidate);
            await CheckBindAsync(new ContractBind(id, b, default), primary);
            await CheckBindAsync(bind, candidate);
            Ensure((await server.UnregisterAssemblyAsync(r2.Assembly, timeout, ct)).ReferencesReleased, "withdraw A");
            await CheckBindAsync(bind, primary);
            using var r3 = new CanarySchemaAssembly("SharpLink.CanarySchemaAlias");
            Ensure((await server.StageCanaryAsync(r1.Assembly, r3.Assembly)).Succeeded, "stage another B");
            await CheckBindAsync(bind, primary);
            await CheckBindAsync(new ContractBind(id, b, default), primary);
            return;
        }

        var current = await SharpLinkDynamicClient.CreateAsync(client, id, ct);
        if (prior is not null)
        {
            var existing = session.CapturePreparedRoute(id, schema: true);
            var operations = session.ContractBindOperationForDiagnostics;
            Ensure(existing.Hash == a && existing.CanaryOwner == b && existing.Target == primary, "A grant kept on B");
            await RejectBorrowAsync();
            Ensure(await client.PrepareCanaryAsync(id, router, ct), "explicitly bind the returning A");
            operations = session.ContractBindOperationForDiagnostics;
            await RejectBorrowAsync();
            Ensure(await client.PromoteCanaryAsync(id, ct), "choose the verified A grant");

            async Task RejectBorrowAsync()
            {
                try
                {
                    await current.PrepareAsync(timeout, ct);
                    throw new InvalidOperationException("The new A view inherited an old declaration on B.");
                }
                catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.FailedPrecondition) { }
                Ensure(await ReadAsync(prior) == "B" && ReferenceEquals(existing, session.CapturePreparedRoute(id, schema: true)) &&
                       session.ContractBindOperationForDiagnostics == operations, "the old view keeps its grant without rebinding");
            }
        }
        await current.PrepareAsync(timeout, ct);
        Ensure(await ReadAsync(current) is null && session.FindSchemaRoute(id, a)?.Target == candidate,
            "the returning A is the actual owner, not the legacy alias on B");
        if (prior is not null)
            Ensure(await ReadAsync(prior) is null, "both views now use the explicitly promoted A");
        if (typed is not null)
            Ensure(ReferenceEquals(typed, session.CapturePreparedRoute(id)), "the original proxy is still on B");

        async Task CheckBindAsync(ContractBind request, VersionTarget expected)
        {
            await using var peer = NewSchemaCanaryClient(port);
            await peer.ConnectAsync(ct);
            var ack = await NStudyClientSession(peer).PrepareContractBindingAsync(request, ct);
            Ensure(ack.Status == ContractBindStatus.Bound && ack.Target == expected, $"unexpected grant: {ack}");
        }

        async Task<string?> ReadAsync(SharpLinkDynamicClient view)
        {
            if (emit)
            {
                using var compiled = new SharpLinkEmitClient(view);
                var request = view.Schema.Methods.Single().RequestTypeIndex;
                var row = view.Schema.Types[request].Fields!.Single().TypeIndex;
                var args = compiled.Create(request, compiled.Create(row, "caller"));
                var result = await compiled.InvokeAsync("ConvertAsync", args, cancellationToken: ct);
                return (string?)((ITuple)result!)[0];
            }
            using var json = JsonDocument.Parse(await view.InvokeAsync("ConvertAsync",
                """[{"Name":"caller"}]"""u8.ToArray(), cancellationToken: ct));
            return json.RootElement.GetProperty("Name").GetString();
        }
    }
}
