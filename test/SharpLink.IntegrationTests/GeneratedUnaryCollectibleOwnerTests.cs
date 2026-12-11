using System.Reflection;

namespace SharpLink.IntegrationTests;

public sealed partial class RuntimeAssemblyIntegrationTests
{
    [Test]
    [NotInParallel]
    public async Task CollectibleGeneratedServerUnaryUsesFallbackAndUnloadsAfterActualSuspension()
    {
        var tracked = await ExecuteCollectibleGeneratedUnaryAsync();
        for (var attempt = 0; attempt < 20 && tracked.AnyAlive; attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            await Task.Delay(20);
        }
        Ensure(!tracked.AnyAlive, $"collectible generated server fallback retained: {tracked.AliveNames}");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<TrackedWeakReferences> ExecuteCollectibleGeneratedUnaryAsync()
    {
        await using var harness = await DynamicHarness.CreateAsync();
        using var plugin = PluginBundle.Load("generated-result-server-fallback");
        plugin.ResetServiceState();
        await RegisterAllAsync(harness, plugin);
        object? proxy = await PrepareGeneratedServiceAsync(harness.Client, plugin.ContractType);
        var tracked = new TrackedWeakReferences();
        var registration = ServerRegistryTestAccessor.Services((SharpLinkServer)harness.Server).Values
            .Single(item => item.ContractType == plugin.ContractType);
        var stub = registration.Stub;
        var stubType = stub.GetType();
        var pool = stubType.GetNestedType("__UnaryResultPool`1", BindingFlags.NonPublic)!
            .MakeGenericType(typeof(int));
        Ensure(stubType.IsCollectible && pool.IsCollectible &&
            !(bool)pool.GetField("Enabled", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!,
            "actual server-owned generated stub must disable the result pool for collectible assemblies");
        tracked.Add("server registration", registration);
        tracked.Add("server generated stub", stub);
        tracked.Add("closed generated pool type", pool);
        tracked.Add("server generated stub type", stubType);
        tracked.Add("prepared proxy", proxy);
        tracked.Add("contract assembly", plugin.ContractAssembly);
        tracked.Add("service assembly", plugin.ServiceAssembly);
        var call = InvokeValueTaskAsync<int>(proxy, plugin.ContractType, "BlockIgnoringCancellationAsync",
            CancellationToken.None).AsTask();
        try
        {
            await plugin.GetStaticTask("BlockStarted").WaitAsync(TimeSpan.FromSeconds(5));
            var peer = ServerRegistryTestAccessor.ActiveConnections((SharpLinkServer)harness.Server).Values.Single();
            Ensure(SpinWait.SpinUntil(() => peer.ActiveCalls == 1 &&
                peer.PreparedBindings.Snapshot().Users == 1 && !call.IsCompleted, TimeSpan.FromSeconds(5)),
                "real server generated invocation is pending");
        }
        finally { plugin.ReleaseBlock(); }
        Ensure(await call.WaitAsync(TimeSpan.FromSeconds(5)) == 43, "collectible generated fallback result");
        await WaitUntilAsync(() => ServerCallAdmissionDiagnostics.ActiveCallCount(harness.Server) == 0);
        Ensure((await harness.Server.UnregisterAssemblyAsync(plugin.ServiceAssembly,
            TimeSpan.FromSeconds(2))).ReferencesReleased, "service release");
        Ensure((await harness.Server.UnregisterAssemblyAsync(plugin.ContractAssembly,
            TimeSpan.FromSeconds(2))).ReferencesReleased, "server contract release");
        Ensure((await harness.Client.UnregisterAssemblyAsync(plugin.ContractAssembly,
            TimeSpan.FromSeconds(2))).ReferencesReleased, "client contract release");
        EnsureClientAndServerCountersAreZero(harness, "collectible generated pending Unary");
        proxy = null;
        stub = null!;
        stubType = null!;
        pool = null!;
        registration = null!;
        tracked.Add("ALC", plugin.Unload());
        return tracked;
    }
}
