namespace SharpLink.IntegrationTests;

public sealed partial class RuntimeAssemblyIntegrationTests
{
    [Test]
    [NotInParallel]
    public Task NonCollectibleRuntimeScopeShouldHoldOwnerAsync()
        => RuntimeCallScopeShouldHoldModuleUntilPhysicalDisposal(false);

    [Test]
    [NotInParallel]
    public Task CollectibleRuntimeScopeShouldKeepFallbackAsync()
        => RuntimeCallScopeShouldHoldModuleUntilPhysicalDisposal(true);

    private static async Task RuntimeCallScopeShouldHoldModuleUntilPhysicalDisposal(bool collectible)
    {
        await using var harness = await DynamicHarness.CreateAsync();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using var plugin = PluginBundle.Load($"runtime-call-scope-{collectible}", collectible: collectible);
        const string probe = "SharpLink.DynamicPlugin.RuntimeCallScopeProbe";
        var contract = plugin.GetContractType("SharpLink.DynamicPlugin.IRuntimeCallScopeProbe");
        Ensure(plugin.ServiceAssembly.IsCollectible == collectible && contract.IsCollectible == collectible,
            "the runtime-loaded inputs must have the requested lifetime shape");
        await RegisterAllAsync(harness, plugin);
        await WaitForRemoteContractManifestAsync(harness.Client, contract);
        var proxy = await PrepareGeneratedServiceAsync(harness.Client, contract);
        var connection = ServerRegistryTestAccessor.ActiveConnections((SharpLinkServer)harness.Server).Values.Single();
        var module = GetDynamicModule(harness.Server, plugin.ServiceAssembly);
        var call = InvokeValueTaskAsync<int>(proxy, contract, "JoinAsync").AsTask();
        long requestId;
        try
        {
            await plugin.GetServiceStaticTask(probe, "HandlerEntered").WaitAsync(guard.Token);
            requestId = connection.LastAcceptedRequestId;
            await WaitUntilAsync(() => connection.CallCancellations.TryGetValue(requestId, out var pending) &&
                pending.HasReadyInvocationForDiagnostics != collectible && pending.HasDeferredServiceScope != collectible);
            Ensure(module.RemainingCalls == 1 && !call.IsCompleted, "the suspended invocation retains its original module");

            plugin.InvokeServiceStatic(probe, "ReleaseHandler");
            await plugin.GetServiceStaticTask(probe, "DisposalEntered").WaitAsync(guard.Token);
            var result = await harness.Server.UnregisterAssemblyAsync(plugin.ServiceAssembly, TimeSpan.Zero, guard.Token);
            Ensure(!result.ReferencesReleased && result.RemainingCalls == 1 &&
                connection.NStudyBindings.Snapshot().Users == 1 && plugin.GetServiceStaticInt(probe, "Disposed") == 0,
                "retirement must not drop the original module, binding or scope while DI cleanup is pending");
        }
        finally
        {
            plugin.InvokeServiceStatic(probe, "ReleaseHandler");
            plugin.InvokeServiceStatic(probe, "ReleaseDisposal");
        }

        try
        {
            _ = await call.WaitAsync(guard.Token);
            throw new InvalidOperationException("A retired module must not send a late successful response.");
        }
        catch (SharpLinkException exception) when (exception.Code == SharpLinkErrorCode.Unavailable)
        {
        }
        await module.WaitForDrainAsync().WaitAsync(guard.Token);
        await WaitUntilAsync(() => connection.ActiveCalls == 0 && connection.NStudyBindings.Snapshot().Users == 0);
        Ensure(plugin.GetServiceStaticInt(probe, "Disposed") == 1, "the original scope disposes exactly once");
    }
}
