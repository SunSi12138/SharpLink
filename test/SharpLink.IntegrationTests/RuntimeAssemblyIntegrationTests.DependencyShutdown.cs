using SharpLink.CodecPublicationProbe;

namespace SharpLink.IntegrationTests;

public sealed partial class RuntimeAssemblyIntegrationTests
{
    [Test]
    [NotInParallel]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task SharedRuntimeShutdownWaitsForBlockedCodecDependant(bool server, bool priorTimeout)
    {
        using var runtime = new SharpLinkRuntimeContextBuilder().Build();
        await using var harness = await DynamicHarness.CreateAsync(
            configureClient: client => client.UseRuntimeContext(runtime),
            configureServer: listener => listener.UseRuntimeContext(runtime));

        var tracked = await StopWithCodecDependantAsync(harness, runtime, server, priorTimeout);
        for (var attempt = 0; attempt < 30 && tracked.AnyAlive; attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            await Task.Delay(20);
        }
        Ensure(!tracked.AnyAlive, $"Shared runtime retained stopped endpoint state: {tracked.AliveNames}");
        GC.KeepAlive(runtime);
        GC.KeepAlive(harness);
    }

    [Test]
    [NotInParallel]
    public async Task ClientShutdownUsesCapturedAssemblyKeysWhenDependencyInspectionRetiresAModule()
    {
        await using var harness = await DynamicHarness.CreateAsync();
        var client = harness.Client;
        var directory = GetProjectOutputDirectory("SharpLink.ReferencedCodecConsumer");
        var context = new PluginLoadContext("retire-during-dependency-sort", directory);
        try
        {
            var provider = context.LoadFromAssemblyPath(Path.Combine(directory, "SharpLink.ReferencedCodecProvider.dll"));
            var consumer = context.LoadFromAssemblyPath(Path.Combine(directory, "SharpLink.ReferencedCodecConsumer.dll"));
            Ensure(client.RegisterAssembly(provider).Succeeded, "register the exact provider");
            Ensure(client.RegisterAssembly(consumer).Succeeded, "register a dependant to retire during ordering");
            Ensure(client.RegisterAssembly(typeof(PublicationProbeManifest).Assembly).Succeeded,
                "register the metadata probe");
            var dependent = GetDynamicModule(client, consumer);
            var retired = false;
            PublicationProbeManifest.OnRead = () =>
            {
                var unregister = client.UnregisterAssemblyAsync(consumer, TimeSpan.Zero);
                Ensure(unregister.IsCompletedSuccessfully && unregister.Result.ReferencesReleased,
                    "the idle dependant must retire while shutdown inspects dependency metadata");
                retired = dependent.State == SharpLinkDynamicModuleState.Released;
            };
            await client.StopAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            Ensure(retired && GetDynamicModuleCount(client) == 0,
                "shutdown must still release the provider after the dependant cleared its metadata");
        }
        finally
        {
            PublicationProbeManifest.OnRead = null;
            context.Unload();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<TrackedWeakReferences> StopWithCodecDependantAsync(
        DynamicHarness harness, SharpLinkRuntimeContext runtime, bool server, bool priorTimeout)
    {
        var directory = GetProjectOutputDirectory("SharpLink.ReferencedCodecConsumer");
        var context = new PluginLoadContext("blocked-codec-dependant", directory);
        var tracked = new TrackedWeakReferences();
        tracked.Add("collectible context", context);
        try
        {
            var provider = context.LoadFromAssemblyPath(Path.Combine(directory, "SharpLink.ReferencedCodecProvider.dll"));
            var consumer = context.LoadFromAssemblyPath(Path.Combine(directory, "SharpLink.ReferencedCodecConsumer.dll"));
            var endpoint = server ? harness.Server.RequireRegistry() : harness.Client.RequireRegistry();
            Ensure(endpoint.RegisterAssembly(provider).Succeeded, "register provider on just the retiring endpoint");
            Ensure(endpoint.RegisterAssembly(consumer).Succeeded, "register dependant after its exact provider");
            var owner = ServerRegistryTestAccessor.DynamicModule(endpoint, provider);
            var dependent = ServerRegistryTestAccessor.DynamicModule(endpoint, consumer);
            var codecs = owner.CodecRegistration;
            tracked.Add("provider registration", codecs);
            tracked.Add("consumer registration", dependent.CodecRegistration);
            // The fixture declares only codec dependencies. Hold the same lease as an
            // intercepted unary call that has not returned after forced cancellation.
            Ensure(dependent.TryAcquire(false, out var lease), "hold a live consumer call");
            Task stop;
            try
            {
                if (priorTimeout)
                {
                    var result = await endpoint.UnregisterAssemblyAsync(consumer, TimeSpan.Zero);
                    Ensure(!result.ReferencesReleased && result.RemainingCalls == 1,
                        "public unregister must report the outstanding lease");
                }
                stop = server ? harness.Server.StopAsync(TimeSpan.FromSeconds(5)).AsTask()
                              : harness.Client.StopAsync().AsTask();
                await WaitUntilAsync(() => server
                    ? owner.State == SharpLinkDynamicModuleState.Draining
                    : dependent.State == SharpLinkDynamicModuleState.DrainTimedOut);
                Ensure(!stop.IsCompleted && dependent.RemainingCalls == 1,
                    "the blocked consumer still owns its module during shutdown");
                Ensure(owner.State != SharpLinkDynamicModuleState.Released &&
                       runtime.CreateGeneratedCodecSnapshot().Values.Any(codec => ReferenceEquals(codec.Owner, codecs)),
                    "provider codecs must remain published while the consumer is blocked");
                codecs.ThrowIfDisposed();
            }
            finally
            {
                lease.Dispose();
            }

            await stop.WaitAsync(TimeSpan.FromSeconds(10));
            Ensure(GetDynamicModuleCount(endpoint) == 0 &&
                   dependent.State == SharpLinkDynamicModuleState.Released &&
                   owner.State == SharpLinkDynamicModuleState.Released,
                "shutdown must retire both modules without retrying from the application");
            Ensure(!runtime.CreateGeneratedCodecSnapshot().Values.Any(codec => ReferenceEquals(codec.Owner, codecs)),
                "the surviving endpoint must not retain the provider's codecs");
            return tracked;
        }
        finally
        {
            context.Unload();
        }
    }
}
