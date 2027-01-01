using System.Reflection;
using System.Text.Json;
using SharpLink.DynamicClient;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    private static Assembly LoadCanary(ModuleLoadContext context, string project)
        => context.LoadFromAssemblyPath(Path.Combine(BuildPaths.Output("SharpLink.CanarySchema" + project),
            "SharpLink.CanarySchema.dll"));

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference UnloadCanary(ref ModuleLoadContext? context)
    {
        var weak = new WeakReference(context);
        context!.Unload();
        context = null;
        return weak;
    }

    [Test, NotInParallel]
    [Arguments("Primary", true)]
    [Arguments("Alias", false)]
    public async Task StageChecksNullableFieldsInWireDirectionAndRetainsOnlyVerifiedViews(string project, bool sameOwner)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = guard.Token;
        var pipe = "n5-canary-" + Guid.NewGuid().ToString("N");
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe)
            .Authenticate("api", RolloutIdentity("tenant-a", "route")).AllowDiscovery("api").Build();
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("hub", pipe).AllowAnonymous("hub").Build();
        ModuleLoadContext? primary = new();
        await using var group = await server.CreateServiceAsync(LoadCanary(primary, project),
            Expose.On("api").AllowGenerationSelection("route"), ct);
        using var caller = new ModuleLoadContext();
        var original = LoadCanary(caller, project);
        await using var module = await client.ImportModuleAsync(original, ct);
        using var replacement = new ModuleLoadContext();
        var candidate = LoadCanary(replacement, "Candidate");
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        await using var peer = await client.OpenSessionAsync("hub", ct);
        var id = group.LastChange.AffectedContracts.Single();
        var a = group.GetPrimaryGeneration(id);
        var old = module.Assets!.Manifest.Contracts.Single(c => c.ContractId == id);
        var proxy = ModuleProxy(peer, old.ContractType);
        var convert = old.ContractType.GetMethod("ConvertAsync")!;
        var argument = Activator.CreateInstance(convert.GetParameters().Single().ParameterType);
        var schema = await SharpLinkDynamicClient.CreateAsync(peer, id, ct);
        var initial = sameOwner ? null : "B";
        Check(await ReadProxy() == initial && await ReadSchema() == initial,
            "The primary did not return its original projection.");

        var staged = await group.TryStageServiceAsync(candidate, group.Revision, ct);
        Check(staged.Succeeded, $"Wider input and narrower output were rejected: {staged.Error}");
        var rollout = staged.Value!;
        var b = rollout.GetCandidateGeneration(id);
        var next = group.Staged![id];
        var offered = next.Contract.Methods.Single();
        var required = old.Methods.Single();
        Check((next.Manifest.RpcAssemblyHash == schema.Schema.AssemblyHash) == sameOwner &&
              required.NativeBinding == offered.NativeBinding && required.SignatureHash != offered.SignatureHash,
            "Expected identical native codecs and distinct discovery projections.");
        await peer.ListSchemasAsync(ct);
        Check(group.GetPrimaryGeneration(id) == a && await ReadProxy() == initial,
            "Zero weight redirected the primary.");
        await ExpectAsync<SharpLinkException>(() => peer.Bind(new RoutedContractView(id, default,
            [offered], RpcGenerationSelection.Exact(a))), e => e.Code == SharpLinkErrorCode.FailedPrecondition);
        await peer.Bind(new RoutedContractView(id, default, [required], RpcGenerationSelection.Exact(b)));
        await rollout.SetWeightAsync(100, cancellationToken: ct);
        await peer.ListSchemasAsync(ct);
        Check(await ReadProxy() == "R2", "An old generated proxy could not use the candidate.");
        if (sameOwner)
            Check(await ReadSchema() == "R2", "A compatible view with unchanged owner could not bind.");
        else
        {
            await ExpectAsync<SharpLinkException>(() => ReadSchema(), e => e.Code == SharpLinkErrorCode.FailedPrecondition);
            // Pairing the old projection with the new fingerprint must also fail.
            await ExpectAsync<SharpLinkException>(() => peer.Bind(new ContractView(id, next.Manifest.RpcAssemblyHash,
                [required])), e => e.Code == SharpLinkErrorCode.FailedPrecondition);
        }

        var promoted = await rollout.PromoteAsync(cancellationToken: ct);
        var inventory = await peer.GetSchemaAsync(id, ct);
        Check(group.GetPrimaryGeneration(id) == b && await ReadProxy() == "R2", "Promotion lost the previous view.");
        await promoted.Retirement.WaitAsync(ct);
        await CheckModuleCollected(UnloadCanary(ref primary));
        var current = SharpLinkDynamicClient.Create(peer, inventory);
        using var json = JsonDocument.Parse(await current.InvokeAsync("ConvertAsync",
            """[{"Name":null}]"""u8.ToArray(), cancellationToken: ct));
        Check(json.RootElement.GetProperty("Name").GetString() == "R2", "The wider input rejected null.");

        var before = group.LastChange;
        var binding = await peer.Bind(new ContractView(id, default, [required]));
        var reverse = await group.TryStageServiceAsync(original, before.Revision, ct);
        Check(reverse.Code == RpcChangeCode.Incompatible && group.LastChange == before && group.Staged == null &&
              group.GetPrimaryGeneration(id) == b && (await peer.GetSchemaAsync(id, ct)).Entry == inventory.Entry &&
              !binding.Retired && ReferenceEquals(binding, await peer.Bind(new ContractView(id, default, [required]))) &&
              await ReadProxy() == "R2", "An incompatible reverse stage changed the directory or the prepared proxy.");

        var again = await group.StageServiceAsync(candidate, before.Revision, ct);
        var final = await again.PromoteAsync(cancellationToken: ct);
        await final.Retirement.WaitAsync(ct);
        await peer.ListSchemasAsync(ct);
        Check(await ReadProxy() == "R2", "A second promotion dropped a verified earlier signature.");
        if (sameOwner) Check(await ReadSchema() == "R2", "A second promotion dropped an unchanged schema owner.");

        var reset = await group.ReplaceServiceAsync(candidate, cancellationToken: ct);
        await reset.Retirement.WaitAsync(ct);
        await peer.ListSchemasAsync(ct);
        await ExpectAsync<SharpLinkException>(() => peer.Bind(new ContractView(id, default, [required])),
            e => e.Code == SharpLinkErrorCode.FailedPrecondition);

        async Task<string?> ReadProxy()
        {
            // Exercise the actual generated proxy without statically loading a
            // fixture of the same assembly identity into the default context.
            var pending = convert.Invoke(proxy, [argument])!;
            var task = (Task)pending.GetType().GetMethod("AsTask")!.Invoke(pending, null)!;
            await task.WaitAsync(ct);
            var result = task.GetType().GetProperty("Result")!.GetValue(task)!;
            return (string?)result.GetType().GetProperty("Name")!.GetValue(result);
        }

        async Task<string?> ReadSchema()
        {
            using var response = JsonDocument.Parse(await schema.InvokeAsync("ConvertAsync",
                """[{"Name":"caller"}]"""u8.ToArray(), cancellationToken: ct));
            return response.RootElement.GetProperty("Name").GetString();
        }
    }
}
