namespace SharpLink.IntegrationTests;

public sealed partial class RuntimeAssemblyIntegrationTests
{
    [Test]
    [NotInParallel]
    public Task TypedRuntimeAcknowledgementKeepsAwaitedOwnerAsync()
        => VerifyRuntimeCallScopeAsync(typedEnabled: true, retireModule: true);

    [Test]
    [NotInParallel]
    public Task PlainRuntimeAcknowledgementUsesExistingOwnerAsync()
        => VerifyRuntimeCallScopeAsync(typedEnabled: false, retireModule: true);

    [Test]
    [NotInParallel]
    public Task PlainRuntimeAcknowledgementWaitsForCleanupAsync()
        => VerifyRuntimeCallScopeAsync(typedEnabled: false, retireModule: false);

    private static async Task VerifyRuntimeCallScopeAsync(bool typedEnabled, bool retireModule)
    {
        const bool collectible = false;
        await using var harness = await DynamicHarness.CreateAsync();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using var plugin = PluginBundle.Load($"runtime-call-scope-{collectible}", collectible: collectible);
        const string probe = "SharpLink.DynamicPlugin.RuntimeCallScopeProbe";
        var contract = plugin.GetContractType("SharpLink.DynamicPlugin.IRuntimeCallScopeProbe");
        Ensure(plugin.ServiceAssembly.IsCollectible == collectible && contract.IsCollectible == collectible,
            "the runtime-loaded inputs must have the requested lifetime shape");
        await RegisterAllAsync(harness, plugin);
        await WaitForRemoteContractManifestAsync(harness.Client, contract);
        var typed = new RuntimeScopeForward();
        if (typedEnabled)
            harness.Server.TypedInterceptors.Add(SharpLinkInterceptorRegistration.Around(typed));
        var proxy = await PrepareGeneratedServiceAsync(harness.Client, contract);
        var connection = ServerRegistryTestAccessor.ActiveConnections((SharpLinkServer)harness.Server).Values.Single();
        var module = GetDynamicModule(harness.Server, plugin.ServiceAssembly);
        var call = ((ValueTask)contract.GetMethod("JoinAsync")!.Invoke(proxy, null)!).AsTask();
        long requestId;
        try
        {
            await plugin.GetServiceStaticTask(probe, "HandlerEntered").WaitAsync(guard.Token);
            requestId = connection.LastAcceptedRequestId;
            await WaitUntilAsync(() => connection.CallCancellations.TryGetValue(requestId, out var pending) &&
                pending.HasReadyInvocationForDiagnostics != typedEnabled &&
                pending.HasDeferredServiceScope != typedEnabled);
            Ensure(Volatile.Read(ref typed.Count) == (typedEnabled ? 1 : 0),
                "the captured typed hook must run only in its configured arm");
            Ensure(module.RemainingCalls == 1 && !call.IsCompleted, "the suspended invocation retains its original module");

            plugin.InvokeServiceStatic(probe, "ReleaseHandler");
            await plugin.GetServiceStaticTask(probe, "DisposalEntered").WaitAsync(guard.Token);
            Ensure(module.RemainingCalls == 1 && connection.NStudyBindings.Snapshot().Users == 1 &&
                plugin.GetServiceStaticInt(probe, "Disposed") == 0, "the physical call still owns blocked DI cleanup");
            Ensure(await Task.WhenAny(call, Task.Delay(75, guard.Token)) != call,
                "payload-less success must not escape while async DI disposal is blocked");
            if (retireModule)
            {
                var result = await harness.Server.UnregisterAssemblyAsync(plugin.ServiceAssembly, TimeSpan.Zero, guard.Token);
                Ensure(!result.ReferencesReleased && result.RemainingCalls == 1,
                    "retirement must not drop the original module while DI cleanup is pending");
            }
        }
        finally
        {
            plugin.InvokeServiceStatic(probe, "ReleaseHandler");
            plugin.InvokeServiceStatic(probe, "ReleaseDisposal");
        }

        if (retireModule)
        {
            try
            {
                await call.WaitAsync(guard.Token);
                throw new InvalidOperationException("A retired module must not send a late successful acknowledgement.");
            }
            catch (SharpLinkException exception) when (exception.Code == SharpLinkErrorCode.Unavailable)
            {
            }
            await module.WaitForDrainAsync().WaitAsync(guard.Token);
        }
        else
        {
            await call.WaitAsync(guard.Token);
            Ensure(plugin.GetServiceStaticInt(probe, "Disposed") == 1, "success observes completed DI cleanup");
        }
        await WaitUntilAsync(() => connection.ActiveCalls == 0 && connection.NStudyBindings.Snapshot().Users == 0);
        Ensure(plugin.GetServiceStaticInt(probe, "Disposed") == 1, "the original scope disposes exactly once");
    }

    private sealed class RuntimeScopeForward : ISharpLinkInterceptor
    {
        internal int Count;

        public ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(TRequest request,
            SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next)
        {
            Interlocked.Increment(ref Count);
            return next.InvokeAsync(request);
        }
    }
}
