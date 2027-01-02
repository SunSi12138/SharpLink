using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using SharpLink.DynamicClient;
using SharpLink.DynamicClient.Emit;

namespace SharpLink.IntegrationTests;

public sealed partial class RuntimeAssemblyIntegrationTests
{
    [Test, NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CanaryCannotSendNullToAPreparedNonNullableSchema(bool emit)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = guard.Token;
        using var first = new CanarySchemaAssembly("SharpLink.CanarySchemaV1");
        using var second = new CanarySchemaAssembly("SharpLink.CanarySchemaV2");
        var id = first.Manifest.Contracts.Single(c => c.ContractType.Name == "IRows").ContractId;
        var original = first.Manifest.RpcAssemblyHash;
        var next = second.Manifest.RpcAssemblyHash;
        Ensure(original != next, "an independent R2 with an additional method");
        await using var provider = new ServiceCollection().AddSingleton(TimeProvider.System).BuildServiceProvider();
        var builder = NewSchemaEvolutionServer(provider);
        builder.EnableSchemaIntrospection(options =>
        {
            options.Allow(id);
            options.Authorize = static identity => identity.Subject == "n-validation";
        });
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = (SharpLinkServer)builder.Build();
        var registered = server.RegisterAssembly(first.Assembly);
        Ensure(registered.Succeeded, $"register R1: {registered.Error}");
        await server.StartAsync(ct);
        await using var client = NewSchemaCanaryClient(port);
        await client.ConnectAsync(ct);
        client.DisableRetry().RequirePublished();
        var view = await SharpLinkDynamicClient.CreateAsync(client, id, ct);
        await view.PrepareAsync(TimeSpan.FromSeconds(5), ct);
        using var compiled = emit ? new SharpLinkEmitClient(view) : null;
        async Task CheckOriginalAsync()
        {
            if (compiled is not null)
            {
                var row = await compiled.InvokeAsync("ReadAsync", cancellationToken: ct);
                Ensure(row is ITuple { Length: 1 } tuple && tuple[0] is "R1", "Emit retains its original non-null row");
                return;
            }
            using var json = JsonDocument.Parse(await view.InvokeAsync("ReadAsync", cancellationToken: ct));
            Ensure(json.RootElement.GetProperty("Name").GetString() == "R1", "dynamic view retains its original row");
        }

        await CheckOriginalAsync();
        var session = NStudyClientSession(client);
        var before = session.CapturePreparedRoute(id, schema: true);
        var staged = await server.StageCanaryAsync(first.Assembly, second.Assembly);
        if (staged.Succeeded)
        {
            // Exercise the actual bad read if staging ever lets the native hash alone authorize R2.
            await client.WaitForRemoteContractAsync(id, next, original, ct);
            Ensure(await client.PrepareCanaryAsync(id, new SharpLinkWeightedGenerationRouter(100), ct), "R2 bound");
        }
        await CheckOriginalAsync();
        Ensure(staged.Error?.Code == SharpLinkAssemblyRegistrationErrorCode.MethodConflict &&
               ReferenceEquals(before, session.CapturePreparedRoute(id, schema: true)) && before.Candidate is null &&
               (await client.GetSchemaAsync(id, ct)).Entry.AssemblyHash == original,
            $"reject before withdrawing any original declaration: {staged.Error}");
    }

    [Test, NotInParallel]
    [Arguments("IRows", false)]
    [Arguments("ITags", false)]
    [Arguments("IInput", false)]
    [Arguments("IUpload", false)]
    [Arguments("ICompatible", true)]
    public async Task CanaryChecksSchemaEdgesInTheirWireDirection(string contract, bool compatible)
    {
        using var first = new CanarySchemaAssembly("SharpLink.CanarySchemaV1");
        using var second = new CanarySchemaAssembly("SharpLink.CanarySchemaV2");
        var old = first.Manifest.Contracts.Single(c => c.ContractType.Name == contract);
        var next = second.Manifest.Contracts.Single(c => c.ContractId == old.ContractId);
        var before = old.Methods.Single();
        var after = next.Methods.Single(m => m.MethodId == before.MethodId);
        Ensure(before.SignatureHash != after.SignatureHash,
            $"The discovery projection must retain each nullability edge: {contract}");
        // Nested element checks now run in generated CLR codecs as well. A
        // change to the tag list must fail even before inspecting discovery.
        Ensure(ServiceRegistration.PreservesMethods(old, next) == (contract != "ITags"),
            $"Only the tag list changes the native codec policy: {contract}");
        await using var provider = new ServiceCollection().AddSingleton(TimeProvider.System).BuildServiceProvider();
        await using var a = (SharpLinkServer)NewSchemaEvolutionServer(provider).Build();
        await using var b = (SharpLinkServer)NewSchemaEvolutionServer(provider).Build();
        Ensure(a.RegisterAssembly(first.Assembly).Succeeded && b.RegisterAssembly(second.Assembly).Succeeded,
            "independent generated services");
        var primary = ServerRegistryTestAccessor.Services(a)[old.ContractId];
        var candidate = ServerRegistryTestAccessor.Services(b)[old.ContractId];
        Ensure(candidate.PreservesSchemaOf(primary) == compatible,
            $"Check the projection independently of native rejection: {contract}");
        Ensure(candidate.PreserveMethodsOf(primary) == compatible,
            $"R1 requests must be accepted by R2, and R2 results must be readable by R1: {contract}");
    }

    private static SharpLinkServerBuilder NewSchemaEvolutionServer(IServiceProvider provider)
    {
        Ensure(SharpLinkAssemblyManifestLoader.TryLoad(typeof(IShutdownCleanupProbe).Assembly, out var host).Succeeded,
            "generated host");
        return NewNStudyServer(new FixedGeneratedManifestSource([host!]), provider).UseTcp(0, IPAddress.Loopback);
    }

    private sealed class CanarySchemaAssembly : IDisposable
    {
        private readonly PluginLoadContext _context;
        internal Assembly Assembly { get; }
        internal ISharpLinkGeneratedAssemblyManifest Manifest { get; }

        internal CanarySchemaAssembly(string project)
        {
            var directory = BuildPaths.Output(project);
            _context = new PluginLoadContext(project, directory);
            Assembly = _context.LoadFromAssemblyPath(Path.Combine(directory, "SharpLink.CanarySchema.dll"));
            Ensure(SharpLinkAssemblyManifestLoader.TryLoad(Assembly, out var source).Succeeded, "generated manifest");
            Manifest = source!;
        }

        public void Dispose() => _context.Unload();
    }
}
