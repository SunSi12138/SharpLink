namespace SharpLink.IntegrationTests;

public sealed partial class RuntimeAssemblyIntegrationTests
{
    [Test]
    [NotInParallel]
    public Task NonCollectibleTypedRuntimeScopeShouldKeepFallbackAsync()
        => VerifyTypedRuntimeCallScopeAsync();

    private static async Task VerifyTypedRuntimeCallScopeAsync()
    {
        const bool collectible = false;
        var mapper = new TypedLeaseValidationMapper();
        await using var harness = await DynamicHarness.CreateAsync(configureServer: builder =>
            builder.UseExceptionMapper(mapper));
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var plugin = PluginBundle.Load($"runtime-call-scope-{collectible}", collectible: collectible);
        const string probe = "SharpLink.DynamicPlugin.RuntimeCallScopeProbe";
        var contract = plugin.GetContractType("SharpLink.DynamicPlugin.IRuntimeCallScopeProbe");
        Ensure(plugin.ServiceAssembly.IsCollectible == collectible && contract.IsCollectible == collectible,
            "the runtime-loaded inputs must have the requested lifetime shape");
        await RegisterAllAsync(harness, plugin);
        await WaitForRemoteContractManifestAsync(harness.Client, contract);
        var typed = new RuntimeScopeForward();
        harness.Server.TypedInterceptors.Add(SharpLinkInterceptorRegistration.Around(typed));
        var proxy = await PrepareGeneratedServiceAsync(harness.Client, contract);
        var connection = ServerRegistryTestAccessor.ActiveConnections((SharpLinkServer)harness.Server).Values.Single();
        var module = GetDynamicModule(harness.Server, plugin.ServiceAssembly);

        const int Warm = 64, Count = 256;
        bool compact = Environment.GetEnvironmentVariable("SHARPLINK_PR1245_COMPACT") == "1";
        var path = Environment.GetEnvironmentVariable("SHARPLINK_PR1245_RECEIPT")
            ?? throw new InvalidOperationException("Missing local validation receipt path.");
        for (var i = 0; i < Warm + Count; i++)
        {
            if (i == Warm)
                SharpLinkServer.ResetValidationTypedLeaseLaunch();
            var index = i < Warm ? i : i - Warm;
            plugin.InvokeServiceStatic(probe, "Reset");
            var successful = InvokeValueTaskAsync<int>(proxy, contract, "JoinAsync").AsTask();
            try
            {
                await plugin.GetServiceStaticTask(probe, "HandlerEntered").WaitAsync(guard.Token);
                var id = connection.LastAcceptedRequestId;
                await WaitUntilAsync(() => SharpLinkServer.ValidationTypedLeaseLaunch.Count == index + 1 &&
                    connection.CallCancellations.TryGetValue(id, out var pending) &&
                    !pending.HasReadyInvocationForDiagnostics && !pending.HasDeferredServiceScope);
                Ensure(module.RemainingCalls == 1 && !successful.IsCompleted,
                    "ordinary typed fallback retains the real handler and original owner");
                plugin.InvokeServiceStatic(probe, "ReleaseHandler");
                await plugin.GetServiceStaticTask(probe, "DisposalEntered").WaitAsync(guard.Token);
                Ensure(!successful.IsCompleted && plugin.GetServiceStaticInt(probe, "Disposed") == 0,
                    "no response or disposal return before the physical gate");
            }
            finally
            {
                plugin.InvokeServiceStatic(probe, "ReleaseHandler");
                plugin.InvokeServiceStatic(probe, "ReleaseDisposal");
            }
            Ensure(await successful.WaitAsync(guard.Token) == 17, "exact original payload");
            await WaitUntilAsync(() => connection.ActiveCalls == 0 &&
                connection.NStudyBindings.Snapshot().Users == 0 && module.RemainingCalls == 0);
            Ensure(plugin.GetServiceStaticInt(probe, "Disposed") == 1, "scope disposes once");
        }
        var measured = SharpLinkServer.ValidationTypedLeaseLaunch;
        Ensure(measured.Count == Count && measured.Pending == Count &&
            measured.Compact == (compact ? Count : 0) && Volatile.Read(ref typed.Count) == Warm + Count,
            "every measured call genuinely suspended through the expected dispatch lane");
        var measuredJson = System.Text.Json.JsonSerializer.Serialize(new
        {
            measured.Count, measured.Pending, measured.Compact, measured.Bytes,
            BPerLaunch = (double)measured.Bytes / measured.Count,
        });
        plugin.InvokeServiceStatic(probe, "ResetFault");
        var failure = InvokeValueTaskAsync<int>(proxy, contract, "JoinAsync").AsTask();
        try
        {
            await plugin.GetServiceStaticTask(probe, "HandlerEntered").WaitAsync(guard.Token);
            await WaitUntilAsync(() => SharpLinkServer.ValidationTypedLeaseLaunch.Count == Count + 1);
            plugin.InvokeServiceStatic(probe, "ReleaseHandler");
            await plugin.GetServiceStaticTask(probe, "DisposalEntered").WaitAsync(guard.Token);
            Ensure(!failure.IsCompleted, "first failure still holds provider disposal");
        }
        finally
        {
            plugin.InvokeServiceStatic(probe, "ReleaseHandler");
            plugin.InvokeServiceStatic(probe, "ReleaseDisposal");
        }
        try
        {
            _ = await failure.WaitAsync(guard.Token);
            throw new InvalidOperationException("Unexpected success on both faults.");
        }
        catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.FailedPrecondition)
        {
        }
        var observed = await mapper.Error.Task.WaitAsync(guard.Token);
        Ensure(observed is AggregateException aggregate && aggregate.InnerExceptions is
            [{ Message: "validation handler fault" }, { Message: "validation disposal fault" }],
            "the acquired typed fallback preserves original fault order");
        await WaitUntilAsync(() => module.RemainingCalls == 0 && connection.ActiveCalls == 0);

        plugin.InvokeServiceStatic(probe, "Reset");
        var call = InvokeValueTaskAsync<int>(proxy, contract, "JoinAsync").AsTask();
        long requestId;
        try
        {
            await plugin.GetServiceStaticTask(probe, "HandlerEntered").WaitAsync(guard.Token);
            requestId = connection.LastAcceptedRequestId;
            await WaitUntilAsync(() => connection.CallCancellations.TryGetValue(requestId, out var pending) &&
                !pending.HasReadyInvocationForDiagnostics && !pending.HasDeferredServiceScope);
            Ensure(Volatile.Read(ref typed.Count) == Warm + Count + 2, "each captured typed hook ran exactly once");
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
        System.IO.File.WriteAllText(path, measuredJson);
    }

    private sealed class TypedLeaseValidationMapper : IRpcExceptionMapper
    {
        internal TaskCompletionSource<Exception> Error { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public SharpLinkException Map(Exception error, SharpLinkServerInvocationContext context)
        {
            Error.TrySetResult(error);
            return new SharpLinkException(SharpLinkErrorCode.FailedPrecondition, "typed lease validation fault");
        }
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
