namespace SharpLink.IntegrationTests;

public sealed partial class RuntimeAssemblyIntegrationTests
{
    [Test]
    [NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public async Task SharedRuntimeKeepsDynamicOwnersUntilLastEndpointRetires(bool retireClientFirst)
    {
        using var runtime = new SharpLinkRuntimeContextBuilder().Build();
        await using var harness = await DynamicHarness.CreateAsync(
            configureClient: client => client.UseRuntimeContext(runtime),
            configureServer: server => server.UseRuntimeContext(runtime));
        var listener = (SharpLinkServer)harness.Server;
        var caller = (SharpLinkClient)harness.Client;
        Ensure(ReferenceEquals(runtime, NStudyClientSession(caller).RuntimeContext) &&
               ReferenceEquals(runtime, NStudyServerConnection(listener).Session.RuntimeContext),
            "Both physical TCP sessions must use the same runtime instance.");
        Ensure(ServerRegistryTestAccessor.ServiceCount(listener) == 0 && caller.PeerHost is null,
            "Sharing codec metadata must not expose any generated service or enable reverse calls.");
        runtime.Dispose();
        var tracked = await ExerciseSharedRegistrationAsync(harness, runtime, retireClientFirst);
        for (var attempt = 0; attempt < 30 && tracked.AnyAlive; attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            await Task.Delay(20);
        }
        Ensure(!tracked.AnyAlive, $"A shared runtime retained plugin state: {tracked.AliveNames}");
        EnsureClientAndServerCountersAreZero(harness, "shared runtime");
        GC.KeepAlive(harness);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<TrackedWeakReferences> ExerciseSharedRegistrationAsync(
        DynamicHarness harness, SharpLinkRuntimeContext runtime, bool retireClientFirst)
    {
        using var plugin = PluginBundle.Load("shared-runtime");
        var assembly = plugin.ContractAssembly;
        var timeout = TimeSpan.FromSeconds(5);
        var client = harness.Client;
        var server = harness.Server;
        Ensure(client.RegisterAssembly(assembly).Succeeded, "The first endpoint reserves the generated manifest.");
        Ensure(!server.RegisterAssembly(plugin.ServiceAssembly).Succeeded &&
               ServerRegistryTestAccessor.DynamicModuleCount(server) == 0,
            "A client registration alone cannot authorize a service dependency on the listener.");
        Ensure(server.RegisterAssembly(assembly).Succeeded && server.RegisterAssembly(plugin.ServiceAssembly).Succeeded,
            "Explicit server registration can use the same codec generation.");
        var registration = GetDynamicModule(client, assembly).CodecRegistration;
        Ensure(ReferenceEquals(registration, ServerRegistryTestAccessor.DynamicModule(server, assembly).CodecRegistration) &&
               ReferenceEquals(registration.Manifest, GetDynamicModule(client, assembly).Manifest),
            "Both endpoints share one generated registration and its adapter scopes.");
        var tracked = CapturePluginRuntimeObjects(client, assembly);
        await WaitForRemoteContractManifestAsync(client, plugin.ContractType);
        var proxy = await PrepareGeneratedServiceAsync(client, plugin.ContractType);
        Ensure(await InvokeValueTaskAsync<int>(proxy, plugin.ContractType, "UnaryAsync", 9, CancellationToken.None) == 10,
            "The physical session still calls a dynamic service after owner closure.");

        if (retireClientFirst)
        {
            EnsureUnregisterReleased(await client.UnregisterAssemblyAsync(assembly, timeout), "first client withdrawal");
            Ensure(!HasLocalProxyDescriptor(client, plugin.ContractType),
                "The remaining server registration grants no proxy rights to this client.");
            registration.ThrowIfDisposed();
            Ensure(client.RegisterAssembly(assembly).Succeeded &&
                   ReferenceEquals(GetDynamicModule(client, assembly).CodecRegistration, registration),
                "Rejoining must use the surviving listener's registration.");
            await WaitForRemoteContractManifestAsync(client, plugin.ContractType);
            proxy = await PrepareGeneratedServiceAsync(client, plugin.ContractType);
            Ensure(await InvokeValueTaskAsync<int>(proxy, plugin.ContractType, "UnaryAsync", 1, CancellationToken.None) == 2,
                "The listener's surviving adapter scopes must support a fresh binding.");
        }

        EnsureUnregisterReleased(await server.UnregisterAssemblyAsync(plugin.ServiceAssembly, timeout), "service");
        EnsureUnregisterReleased(await server.UnregisterAssemblyAsync(assembly, timeout), "listener");
        registration.ThrowIfDisposed();
        Ensure(HasLocalProxyDescriptor(client, plugin.ContractType) &&
               registration.Codecs.Keys.All(runtime.CreateGeneratedCodecSnapshot().ContainsKey),
            "Listener teardown must preserve the remaining caller's codecs.");
        EnsureUnregisterReleased(await client.UnregisterAssemblyAsync(assembly, timeout), "final caller");
        Ensure(!runtime.CreateGeneratedCodecSnapshot().Values.Any(codec => ReferenceEquals(codec.Owner, registration)),
            "The last withdrawal must remove every codec owned by that generation.");
        try
        {
            registration.ThrowIfDisposed();
            throw new Exception("The final endpoint did not dispose the generated adapter scope.");
        }
        catch (ObjectDisposedException) { }
        tracked.Add("AssemblyLoadContext", plugin.Unload());
        return tracked;
    }

    [Test]
    [NotInParallel]
    public async Task SharedRuntimeConcurrentPublicationAndDrainRetainIndependentCatalogEntries()
    {
        using var runtime = new SharpLinkRuntimeContextBuilder().Build();
        await using var harness = await DynamicHarness.CreateAsync(
            configureClient: client => client.UseRuntimeContext(runtime),
            configureServer: server => server.UseRuntimeContext(runtime));
        using var first = PluginBundle.Load("shared-a", loadService: false);
        using var second = PluginBundle.Load("shared-b", loadService: false);
        for (var i = 0; i < 8; i++)
        {
            var results = await Task.WhenAll(
                Task.Run(() => harness.Client.RegisterAssembly(first.ContractAssembly)),
                Task.Run(() => harness.Server.RegisterAssembly(second.ContractAssembly)));
            Ensure(results.All(static result => result.Succeeded), "Independent contract publications must succeed.");
            var snapshot = runtime.CreateGeneratedCodecSnapshot();
            foreach (var plugin in new[] { first, second })
            {
                Ensure(snapshot.Values.Any(codec => ReferenceEquals(codec.Owner.OwnerAssembly, plugin.ContractAssembly)),
                    "The context must retain both exact collectible assembly generations.");
            }
            var timeout = TimeSpan.FromSeconds(5);
            var drains = await Task.WhenAll(
                Task.Run(async () => await harness.Client.UnregisterAssemblyAsync(first.ContractAssembly, timeout)),
                Task.Run(async () => await harness.Server.UnregisterAssemblyAsync(second.ContractAssembly, timeout)));
            Ensure(drains.All(static result => result.ReferencesReleased), "Concurrent drains must release both modules.");
            Ensure(!runtime.CreateGeneratedCodecSnapshot().Values.Any(codec =>
                ReferenceEquals(codec.Owner.OwnerAssembly, first.ContractAssembly) ||
                ReferenceEquals(codec.Owner.OwnerAssembly, second.ContractAssembly)),
                "A stale sibling candidate must not republish a retired factory.");
        }
    }
}
