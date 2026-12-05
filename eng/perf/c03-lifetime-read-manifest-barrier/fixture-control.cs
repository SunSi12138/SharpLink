using System.Reflection;

namespace SharpLink.IntegrationTests;

public sealed partial class RuntimeAssemblyIntegrationTests
{
    [Test]
    [NotInParallel]
    [Arguments("tcp")]
    [Arguments("shared-memory")]
    public Task NStudyAwaitedUnaryDoesNotKeepTheCollectibleResultAssembly(string transport)
        => VerifyCollectibleUnaryResultAsync(transport, intercept: false);

    [Test]
    [NotInParallel]
    [Arguments("tcp")]
    [Arguments("shared-memory")]
    public Task NStudyInterceptedUnaryDoesNotKeepTheCollectibleResultAssembly(string transport)
        => VerifyCollectibleUnaryResultAsync(transport, intercept: true);

    private static async Task VerifyCollectibleUnaryResultAsync(string transport, bool intercept)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = budget.Token;
        await using var harness = await DynamicHarness.CreateAsync(sharedMemory: transport == "shared-memory");
        var session = NStudyClientSession((SharpLinkClient)harness.Client);
        var directory = GetProjectOutputDirectory("SharpLink.CodecPublicationDrainProvider");
        var path = Path.Combine(directory, "SharpLink.CodecPublicationDrainProvider.dll");
        var serverContext = new PluginLoadContext($"unary-result-server-{transport}", directory);
        var mode = Environment.GetEnvironmentVariable("C03_MANIFEST_MODE");
        Ensure(mode is "old" or "repaired", "explicit manifest control mode required");
        var server = (SharpLinkServer)harness.Server;
        var broadcastStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseBroadcast = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.ContractManifestPublishBarrierForTesting = () =>
        {
            broadcastStarted.TrySetResult();
            return releaseBroadcast.Task;
        };
        try
        {
            var provider = serverContext.LoadFromAssemblyPath(path);
            Ensure(harness.Server.RegisterAssembly(provider).Succeeded, "the server registers its own matching assembly");
            await broadcastStarted.Task.WaitAsync(ct);
            var retired = await RoundTripAndRetireUnaryResultAsync(harness, directory, path, intercept, ct,
                mode == "repaired" ? releaseBroadcast : null)
                .ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            for (var i = 0; retired.IsAlive && i < 24; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                if (retired.IsAlive)
                    await Task.Delay(25, ct);
            }
            Ensure(!retired.IsAlive && ReferenceEquals(NStudyClientSession((SharpLinkClient)harness.Client), session),
                "the completed logical RPC must not keep the client assembly alive or retire its physical Session");
            Ensure(mode == "repaired" && releaseBroadcast.Task.IsCompletedSuccessfully &&
                session.NStudyBindOperationForDiagnostics == 1,
                "the released exact manifest must permit precisely one Bind on the original Session");
            WriteC03ManifestReceipt(transport, intercept, mode!, session,
                oldManifestRejected: false, released: true, collectibleReleased: true, failure: null);
        }
        catch (SharpLinkException error) when (mode == "old" &&
            error.Code == SharpLinkErrorCode.FailedPrecondition)
        {
            Ensure(error.Message.Contains(
                "Remote contract manifest does not advertise RPC contract 'SharpLink.CodecPublicationDrainProvider.IDrainService'",
                StringComparison.Ordinal) &&
                error.Message.Contains("remote manifest generation=0.", StringComparison.Ordinal),
                "old control must reproduce the exact original missing-contract failure");
            Ensure(broadcastStarted.Task.IsCompletedSuccessfully && !releaseBroadcast.Task.IsCompleted &&
                ReferenceEquals(NStudyClientSession((SharpLinkClient)harness.Client), session) &&
                session.NStudyBindOperationForDiagnostics == 0 && session.NStudyPreparedCount == 0,
                "old generation must reject before Bind, on the original Session, with the broadcast held");
            WriteC03ManifestReceipt(transport, intercept, mode!, session,
                oldManifestRejected: true, released: false, collectibleReleased: false, failure: error.Message);
            throw;
        }
        finally
        {
            releaseBroadcast.TrySetResult();
            server.ContractManifestPublishBarrierForTesting = null;
            serverContext.Unload();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<WeakReference> RoundTripAndRetireUnaryResultAsync(
        DynamicHarness harness, string directory, string path, bool intercept, CancellationToken ct,
        TaskCompletionSource? releaseBroadcast)
    {
        var loader = new PluginLoadContext("typed-unary-result-client", directory);
        var hold = new UnaryResultHold();
        var forwarder = intercept ? new UnaryResultForwarder() : null;
        try
        {
            var assembly = loader.LoadFromAssemblyPath(path);
            var contract = FeedType(assembly, "IDrainService");
            var payload = FeedType(assembly, "DrainPayload");
            Ensure(payload.IsCollectible && harness.Client.RegisterAssembly(assembly).Succeeded,
                "a separate collectible client registers the actual result type");
            var proxy = CreatePreparedGeneratedProxy(harness.Client, contract);
            if (releaseBroadcast is not null)
            {
                var ready = harness.Client.WaitForRemoteContractAsync(proxy.ContractId,
                    GetDynamicModule(harness.Client, assembly).Manifest.RpcAssemblyHash, ct);
                Ensure(!ready.IsCompleted && !releaseBroadcast.Task.IsCompleted,
                    "registration and Ready cannot substitute for exact manifest publication");
                releaseBroadcast.TrySetResult();
                await ready;
            }
            // Old control leaves the broadcast held and executes the original line.
            await proxy.PrepareAsync(ct);
            if (forwarder is not null)
                harness.Client.ReplaceInterceptors([forwarder]);
            harness.Server.ReplaceInterceptors([hold]);
            var read = (Task<int>)typeof(RuntimeAssemblyIntegrationTests)
                .GetMethod(nameof(ReadCollectibleUnaryResultAsync), BindingFlags.Static | BindingFlags.NonPublic)!
                .MakeGenericMethod(payload).Invoke(null, [proxy.Service, contract, Activator.CreateInstance(payload, 37)!, ct])!;
            await hold.Entered.Task.WaitAsync(ct);
            Ensure(!read.IsCompleted, "the result was genuinely asynchronous on the generated public proxy");
            hold.Release.TrySetResult();
            Ensure(await read.WaitAsync(ct) == 37, "the original generated codec returns the typed result");
            Ensure(forwarder is null || forwarder.Visits == 1,
                "the genuinely asynchronous intercepted call took the logical invocation wrapper");
            var retired = await harness.Client.UnregisterAssemblyAsync(assembly, TimeSpan.FromSeconds(5), ct);
            Ensure(retired.ReferencesReleased, "the original local registration retires after the call");
            return new WeakReference(loader);
        }
        finally
        {
            hold.Release.TrySetResult();
            harness.Server.ReplaceInterceptors([]);
            if (forwarder is not null)
                harness.Client.ReplaceInterceptors([]);
            loader.Unload();
        }
    }

    private static void WriteC03ManifestReceipt(string transport, bool intercept, string mode,
        RpcSession session, bool oldManifestRejected, bool released, bool collectibleReleased,
        string? failure)
    {
        var directory = Environment.GetEnvironmentVariable("C03_MANIFEST_RECEIPTS")
            ?? throw new InvalidOperationException("Receipt directory required.");
        var name = transport + "-" + (intercept ? "intercepted" : "awaited") + ".json";
        File.WriteAllText(Path.Combine(directory, name), System.Text.Json.JsonSerializer.Serialize(new
        {
            transport,
            intercept,
            mode,
            session = session.Id,
            sameSession = true,
            bindOperations = session.NStudyBindOperationForDiagnostics,
            preparedCount = session.NStudyPreparedCount,
            broadcastEntered = true,
            broadcastReleased = released,
            oldManifestRejected,
            exactManifestWaitObserved = released,
            collectibleReleased,
            failure
        }));
    }

    private static async Task<int> ReadCollectibleUnaryResultAsync<T>(
        object proxy, Type contract, object payload, CancellationToken ct)
    {
        var value = await InvokeValueTaskAsync<T>(proxy, contract, "EchoAsync", payload, ct);
        return (int)typeof(T).GetProperty("Value")!.GetValue(value)!;
    }

    private sealed class UnaryResultHold : ISharpLinkServerInterceptor
    {
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask InvokeAsync(SharpLinkServerInvocationContext context, SharpLinkServerInvocationDelegate next)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(context.CancellationToken);
            await next(context);
        }
    }

    private sealed class UnaryResultForwarder : ISharpLinkClientInterceptor
    {
        private int _visits;

        internal int Visits => Volatile.Read(ref _visits);

        public ValueTask<SharpLinkClientInvocationResult> InvokeAsync(
            SharpLinkClientInvocationContext context, SharpLinkClientInvocationDelegate next)
        {
            Interlocked.Increment(ref _visits);
            return next(context);
        }
    }
}
