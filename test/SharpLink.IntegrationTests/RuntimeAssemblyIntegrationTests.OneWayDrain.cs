using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;

namespace SharpLink.IntegrationTests;

public sealed partial class RuntimeAssemblyIntegrationTests
{
    [Test]
    [NotInParallel]
    [Arguments("Singleton", "NotifyStreamAsync")]
    [Arguments("Call", "NotifyStreamAsync")]
    [Arguments("Singleton", "ReceiveStreamAsync")]
    [Arguments("Call", "ReceiveStreamAsync")]
    [Arguments("Singleton", "NotifyAsync")]
    [Arguments("Call", "NotifyAsync")]
    public Task DynamicInputDrainShouldHoldServiceUntilPhysicalDecodeExits(string lifetime, string method)
        => VerifyDynamicInputDrainAsync(lifetime, method, "success");

    [Test]
    [NotInParallel]
    [Arguments("Singleton", "throw")]
    [Arguments("Call", "throw")]
    [Arguments("Singleton", "cancel")]
    [Arguments("Call", "cancel")]
    [Arguments("Singleton", "replace")]
    [Arguments("Call", "replace")]
    public Task DynamicOneWayInputTerminalShouldRetainPhysicalOwner(string lifetime, string terminal)
        => VerifyDynamicInputDrainAsync(lifetime, "NotifyStreamAsync", terminal);

    private static async Task VerifyDynamicInputDrainAsync(string lifetime, string method, string terminal)
    {
        var clock = UseRealTimerControl ? null : new SharpLink.UnitTests.Runtime.ManualTimeProvider();
        var harness = await DynamicHarness.CreateAsync(
            sharedMemory: Environment.GetEnvironmentVariable("SHARPLINK_DRAIN_TRANSPORT") == "sharedmemory",
            configureServer: clock is null ? null : builder => builder.UseTimeProvider(clock));
        await harness.RunTimerTestAsync(() => CheckInputDrainAndCollectionAsync(harness, lifetime, method, terminal, clock), clock);
    }

    private static async Task CheckInputDrainAndCollectionAsync(DynamicHarness harness, string lifetime, string method,
        string terminal, SharpLink.UnitTests.Runtime.ManualTimeProvider? clock)
    {
        var receiverClock = ((SharpLinkRuntimeContext)SnapshotField(harness.Server, "_runtimeContext")).TimeProvider;
        Ensure(ReferenceEquals(receiverClock, clock ?? TimeProvider.System),
            "input retirement must use the server's configured clock");
        RecordTimerControl(receiverClock);
        var weak = await ExerciseDynamicInputDrainAsync(harness, lifetime, method, terminal, clock)
            .ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        for (var attempt = 0; attempt < 10 && weak.IsAlive; attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            await Task.Yield();
        }
        Ensure(!weak.IsAlive, "retired input plugin collects while client and server remain active");
        var output = Environment.GetEnvironmentVariable("SHARPLINK_DRAIN_RESULTS");
        if (output is not null)
        {
            Directory.CreateDirectory(output);
            File.WriteAllText(Path.Combine(output, $"{lifetime}-{method}-{terminal}.json"),
                JsonSerializer.Serialize(new
                {
                    lifetime,
                    method,
                    terminal,
                    alcCollected = true,
                    source = Environment.GetEnvironmentVariable("GITHUB_SHA")
                }));
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<WeakReference> ExerciseDynamicInputDrainAsync(
        DynamicHarness harness, string lifetime, string method, string terminal,
        SharpLink.UnitTests.Runtime.ManualTimeProvider? clock)
    {
        using var plugin = PluginBundle.Load($"dynamic-input-drain-{lifetime}-{method}");
        const string serviceProbe = "SharpLink.DynamicPlugin.OneWayDrainService";
        var codec = plugin.GetContractType("SharpLink.DynamicPlugin.DrainItemCodec");
        codec.GetMethod("Reset")!.Invoke(null, null);
        plugin.InvokeServiceStatic(serviceProbe, "Reset");
        plugin.ServiceAssembly.GetType(serviceProbe)!.GetProperty("Outcome")!.SetValue(null, terminal);
        await RegisterAllAsync(harness, plugin);
        var contract = plugin.GetContractType($"SharpLink.DynamicPlugin.IOneWayDrain{lifetime}");
        await WaitForRemoteContractManifestAsync(harness.Client, contract);
        object? proxy = await PrepareGeneratedServiceAsync(harness.Client, contract);
        var module = GetDynamicModule(harness.Server, plugin.ServiceAssembly);
        Task call;
        Task? pendingRetirement = null;
        DrainReplacementContext? replacementContext = null;
        Assembly? replacement = null;
        if (method == "NotifyAsync")
            call = InvokeValueTaskAsync(proxy, contract, method, CancellationToken.None).AsTask();
        else
            call = InvokeValueTaskAsync(proxy, contract, method, codec.GetMethod("Items")!.Invoke(null, null)!, CancellationToken.None).AsTask();
        try
        {
            await plugin.GetServiceStaticTask(serviceProbe, "HandlerEntered").WaitAsync(TimeSpan.FromSeconds(5));
            if (method != "NotifyAsync")
            {
                await ((Task)codec.GetProperty("DecodeEntered")!.GetValue(null)!).WaitAsync(TimeSpan.FromSeconds(5));
                var handler = plugin.GetServiceStaticTask(serviceProbe, "HandlerTask");
                try
                {
                    await handler.WaitAsync(TimeSpan.FromSeconds(5));
                    Ensure(terminal is "success" or "replace", $"expected handler outcome {terminal}, got success");
                }
                catch (InvalidOperationException exception) when (
                    terminal == "throw" && handler.IsFaulted && exception.Message == "DYNAMIC_INPUT_HANDLER_FAILURE")
                { }
                catch (OperationCanceledException) when (terminal == "cancel" && handler.IsCanceled) { }
            }
            var activeStreams = module.RemainingStreams;
            var grace = TimeSpan.FromSeconds(2);
            var heldUntilDeadline = true;
            async Task<T> AwaitRetirementAsync<T>(ValueTask<T> retirement)
            {
                if (clock is null)
                    return await retirement;

                var pending = retirement.AsTask();
                pendingRetirement = pending;
                var due = clock.GetTimestamp() + grace.Ticks;
                await WaitUntilAsync(() => pending.IsCompleted || clock.HasActiveTimerAt(due));
                clock.Advance(grace - TimeSpan.FromTicks(1));
                // Read an early result before asserting so the physical-exit defect keeps its exact marker.
                heldUntilDeadline = !pending.IsCompleted && !module.ForcedCancellation.IsCancellationRequested &&
                    module.State == SharpLinkDynamicModuleState.Draining && module.RemainingCalls == 1;
                clock.Advance(TimeSpan.FromTicks(1));
                return await pending.WaitAsync(TimeSpan.FromSeconds(5));
            }

            bool released;
            int calls;
            if (terminal == "replace")
            {
                replacementContext = new DrainReplacementContext(plugin.ContractAssembly);
                replacement = replacementContext.LoadFromAssemblyPath(plugin.ServiceAssembly.Location);
                var result = await AwaitRetirementAsync(harness.Server.ReplaceAssemblyAsync(
                    plugin.ServiceAssembly, replacement, grace));
                Ensure(result.Succeeded, $"compatible service replacement: {result.Error}");
                released = result.ReferencesReleased;
                calls = result.RemainingCalls;
            }
            else
            {
                var result = await AwaitRetirementAsync(
                    harness.Server.UnregisterAssemblyAsync(plugin.ServiceAssembly, grace));
                released = result.ReferencesReleased;
                calls = result.RemainingCalls;
            }
            var disposed = plugin.GetServiceStaticInt(serviceProbe, "Disposed");
            var decodes = (int)codec.GetProperty("ActiveDecodes")!.GetValue(null)!;
            Console.WriteLine($"DYNAMIC_INPUT_DRAIN lifetime={lifetime} method={method} terminal={terminal} streams={activeStreams} released={released} disposed={disposed} activeDecodes={decodes} calls={calls}");
            if (method == "NotifyStreamAsync" && released && disposed > 0 && decodes == 1)
                throw new InvalidOperationException("DYNAMIC_ONEWAY_PHYSICAL_EXIT_V1: generated dynamic service retired while its input Codec was still executing.");
            Ensure(!released, "physical work must keep the old service module owned");
            Ensure(disposed == 0, "service disposal must follow physical input exit");
            Ensure(calls == 1, "one invocation owns the service module");
            Ensure(activeStreams == (method == "NotifyAsync" ? 0 : 1),
                "only calls with stream ownership occupy the module stream census");
            Ensure(heldUntilDeadline && module.ForcedCancellation.IsCancellationRequested &&
                   module.State == SharpLinkDynamicModuleState.DrainTimedOut,
                "the full grace must precede forced retirement while physical input is held");
            Ensure(decodes == (method == "NotifyAsync" ? 0 : 1), "the decoder remains held through retirement");
        }
        catch when (clock is not null)
        {
            harness.PendingTimerWork = Task.WhenAll(call, pendingRetirement ?? Task.CompletedTask);
            throw;
        }
        finally
        {
            codec.GetMethod("ReleaseDecode")!.Invoke(null, null);
            plugin.InvokeServiceStatic(serviceProbe, "ReleaseHandler");
        }
        try
        {
            await call.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (TimeoutException) when (clock is not null)
        {
            harness.PendingTimerWork = call;
            throw;
        }
        catch (SharpLinkException exception) when (
            method == "ReceiveStreamAsync" && exception.Code == SharpLinkErrorCode.Unavailable)
        {
            // The two-second module grace elapsed while the physical decoder was held.
        }
        // A timed-out retirement keeps its original result; its owned background cleanup
        // subsequently publishes Released rather than rewriting ReferencesReleased.
        await WaitUntilAsync(() => module.State == SharpLinkDynamicModuleState.Released);
        Ensure(plugin.GetServiceStaticInt(serviceProbe, "Disposed") == 1, "service disposes exactly once");
        Ensure((int)codec.GetProperty("ActiveDecodes")!.GetValue(null)! == 0, "decoder exited physically");
        Ensure(module.RemainingCalls == 0 && module.RemainingStreams == 0, "module counters balance");
        if (replacement is not null)
        {
            Ensure((await AwaitTimerUnregisterAsync(
                harness.Server.UnregisterAssemblyAsync(replacement, TimeSpan.FromSeconds(2)), clock)).ReferencesReleased,
                "replacement service cleanup");
            replacement = null;
            replacementContext!.Unload();
            replacementContext = null;
        }
        Ensure((await AwaitTimerUnregisterAsync(
            harness.Server.UnregisterAssemblyAsync(plugin.ContractAssembly, TimeSpan.FromSeconds(2)), clock)).ReferencesReleased,
            "server contract cleanup");
        Ensure((await harness.Client.UnregisterAssemblyAsync(plugin.ContractAssembly, TimeSpan.FromSeconds(2))).ReferencesReleased,
            "client contract cleanup");
        proxy = null;
        contract = codec = null!;
        pendingRetirement = null;
        call = null!;
        return plugin.Unload();
    }

    private sealed class DrainReplacementContext(Assembly contract) : AssemblyLoadContext(isCollectible: true)
    {
        protected override Assembly? Load(AssemblyName name)
            => AssemblyName.ReferenceMatchesDefinition(name, contract.GetName())
                ? contract
                : Default.Assemblies.FirstOrDefault(a => AssemblyName.ReferenceMatchesDefinition(name, a.GetName()));
    }
}
