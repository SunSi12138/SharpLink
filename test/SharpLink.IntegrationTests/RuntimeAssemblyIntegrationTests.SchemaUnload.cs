namespace SharpLink.IntegrationTests;

public sealed partial class RuntimeAssemblyIntegrationTests
{
    private const string PublishedPluginContract = "SharpLink.DynamicPlugin.IRetiredConnectionService";

    [Test, NotInParallel]
    public async Task SchemaTypeAllowlistReleasesUnregisteredContractWithoutAuthorizingReload()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        // Allow<T> needs the plugin type before Build. Do not let either endpoint
        // import that plugin through the global catalog as a permanent static module.
        var host = SharpLinkAssemblyManifestLoader.TryLoad(typeof(IShutdownCleanupProbe).Assembly, out var manifest);
        Ensure(host.Succeeded, $"load static host manifest: {host.Error}");
        var source = new FixedGeneratedManifestSource([manifest!]);
        using var original = PluginBundle.Load("schema-allowed");
        SharpLinkServerBuilder? builder = null;
        SharpLinkSchemaIntrospectionOptions? options = null;
        await using var harness = await DynamicHarness.CreateAsync(
            configureClient: client => client.UseGeneratedManifestSource(source)
                .UseAuthenticator(SharpLinkAuthenticator.CreateClient(
                    static _ => ValueTask.FromResult<ReadOnlyMemory<byte>>("reader"u8.ToArray()))),
            configureServer: server =>
            {
                builder = server;
                server.UseGeneratedManifestSource(source);
                server.RequireAuthentication().UseAuthenticator(SharpLinkAuthenticator.CreateServer(
                    static (request, _) => ValueTask.FromResult(request.Payload.Span.SequenceEqual("reader"u8)
                        ? SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext("reader"))
                        : SharpLinkAuthenticationResult.Reject())));
                server.EnableSchemaIntrospection(configuration =>
                {
                    options = configuration;
                    configuration.Authorize = static identity => identity.Subject == "reader";
                    AllowPluginSchema(configuration, original);
                });
            });

        RegisterSchemaPlugin(harness.Server, original);
        var entry = (await harness.Client.ListSchemasAsync(ct)).Single();
        Ensure(entry.ContractName == PublishedPluginContract, "only the exact allowed type is published");
        Ensure((await harness.Client.GetSchemaAsync(entry.ContractId, ct)).Entry == entry,
            "the discoverable plugin serves its schema over TCP");
        await UnregisterSchemaPluginAsync(harness.Server, original, ct);
        var weak = UnloadSchemaPlugin(original);
        for (var attempt = 0; attempt < 20 && weak.AnyAlive; attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            await Task.Delay(20, ct);
        }
        Ensure(!weak.AnyAlive, $"live schema policy retained {weak.AliveNames}");

        // The same DLL, name, wire ID and fingerprint in a fresh load context
        // must not inherit the original Type's schema publication permission.
        using var reloaded = PluginBundle.Load("schema-reloaded");
        RegisterSchemaPlugin(harness.Server, reloaded);
        var current = harness.Server.GetLocalVersionInventory().Registrations
            .Single(registration => registration.ContractId == entry.ContractId);
        Ensure(current.AssemblyHash == entry.AssemblyHash, "replacement has the original wire identity");
        Ensure((await harness.Client.ListSchemasAsync(ct)).Count == 0, "reload must remain hidden from List");
        try
        {
            await harness.Client.GetSchemaAsync(entry.ContractId, ct);
            throw new InvalidOperationException("reload must remain hidden from Get");
        }
        catch (SharpLinkException exception) when (exception.Code == SharpLinkErrorCode.NotFound) { }
        await UnregisterSchemaPluginAsync(harness.Server, reloaded, ct);
        GC.KeepAlive(builder);
        GC.KeepAlive(options);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void AllowPluginSchema(SharpLinkSchemaIntrospectionOptions options, PluginBundle plugin)
    {
        var contract = plugin.GetContractType(PublishedPluginContract);
        Ensure(contract.IsCollectible, "the fixture must use a collectible contract");
        typeof(SharpLinkSchemaIntrospectionOptions).GetMethods()
            .Single(static method => method.Name == nameof(SharpLinkSchemaIntrospectionOptions.Allow) &&
                method.IsGenericMethodDefinition)
            .MakeGenericMethod(contract).Invoke(options, null);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void RegisterSchemaPlugin(ISharpLinkServer server, PluginBundle plugin)
    {
        var contracts = server.RegisterAssembly(plugin.ContractAssembly);
        Ensure(contracts.Succeeded, $"register schema contracts: {contracts.Error}");
        var services = server.RegisterAssembly(plugin.ServiceAssembly);
        Ensure(services.Succeeded, $"register schema services: {services.Error}");
    }

    private static async Task UnregisterSchemaPluginAsync(ISharpLinkServer server, PluginBundle plugin, CancellationToken ct)
    {
        var grace = TimeSpan.FromSeconds(5);
        Ensure((await server.UnregisterAssemblyAsync(plugin.ServiceAssembly, grace, ct)).ReferencesReleased,
            "release schema services");
        Ensure((await server.UnregisterAssemblyAsync(plugin.ContractAssembly, grace, ct)).ReferencesReleased,
            "release schema contracts");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static TrackedWeakReferences UnloadSchemaPlugin(PluginBundle plugin)
    {
        var weak = new TrackedWeakReferences();
        weak.Add("allowed Type", plugin.GetContractType(PublishedPluginContract));
        weak.Add("contract assembly", plugin.ContractAssembly);
        weak.Add("load context", plugin.Unload());
        return weak;
    }
}
