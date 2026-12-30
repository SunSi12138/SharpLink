using System.Reflection;

namespace SharpLink.IntegrationTests;

public sealed partial class RuntimeAssemblyIntegrationTests
{
    [Test]
    [NotInParallel]
    [Arguments(false, false, false)]
    [Arguments(false, true, false)]
    [Arguments(true, false, false)]
    [Arguments(true, true, false)]
    [Arguments(false, false, true)]
    [Arguments(false, true, true)]
    public async Task AwaitedDynamicUnaryReleasesItsCollectibleClientAssembly(
        bool sharedMemory, bool collectibleResult, bool observeClient)
    {
        await VerifyDynamicUnaryUnloadAsync(sharedMemory, collectibleResult, observeClient, intercepted: false);
        await VerifyDynamicUnaryUnloadAsync(sharedMemory, collectibleResult, observeClient, intercepted: true);
    }

    [Test]
    [NotInParallel]
    public Task CollectibleResponseRemainsUnloadableWithGlobalPayloadHooks()
        => VerifyDynamicUnaryUnloadAsync(sharedMemory: true, collectibleResult: true, observeClient: false,
            intercepted: false, typedHooks: true);

    private static async Task VerifyDynamicUnaryUnloadAsync(
        bool sharedMemory, bool collectibleResult, bool observeClient, bool intercepted, bool typedHooks = false)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var clientHooks = new CollectiblePayloadHooks();
        var serverHooks = new CollectiblePayloadHooks();
        await using var harness = await DynamicHarness.CreateAsync(sharedMemory: sharedMemory,
            requestTimeout: intercepted ? TimeSpan.FromSeconds(30) : null,
            configureClient: typedHooks ? builder => builder
                .AddInterceptor(SharpLinkInterceptorRegistration.Request(clientHooks))
                .AddInterceptor(SharpLinkInterceptorRegistration.Response(clientHooks)) : null,
            configureServer: typedHooks ? builder => builder
                .AddInterceptor(SharpLinkInterceptorRegistration.Request(serverHooks))
                .AddInterceptor(SharpLinkInterceptorRegistration.Response(serverHooks)) : null);
        var directory = GetProjectOutputDirectory("SharpLink.CodecPublicationDrainProvider");
        var path = Path.Combine(directory, "SharpLink.CodecPublicationDrainProvider.dll");
        var serverContext = new PluginLoadContext("dynamic-unary-result-server", directory);
        try
        {
            var provider = serverContext.LoadFromAssemblyPath(path);
            Ensure(harness.Server.RegisterAssembly(provider).Succeeded, "the listener registers the matching contract");
            var service = provider.GetType("SharpLink.CodecPublicationDrainProvider.DrainService", throwOnError: true)!;
            var retired = await RetireCompletedDynamicUnaryAsync(
                    harness, directory, path, service, collectibleResult, observeClient, intercepted, budget.Token)
                .ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            if (typedHooks)
                Ensure(clientHooks.Hits == (1, 1) && serverHooks.Hits == (1, 1),
                    "both hooks on both ends saw the real collectible payload, once");
            for (var i = 0; retired.IsAlive && i < 24; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                if (retired.IsAlive)
                    await Task.Delay(25, budget.Token);
            }
            Ensure(!retired.IsAlive, "the completed Unary must not root the old client load context");
        }
        finally { serverContext.Unload(); }
    }

    private sealed class CollectiblePayloadHooks : ISharpLinkInterceptor
    {
        private int _requests;
        private int _responses;
        internal (int Requests, int Responses) Hits => (Volatile.Read(ref _requests), Volatile.Read(ref _responses));

        public TRequest OnRequest<TRequest>(TRequest request, SharpLinkUnaryCallContext context)
        {
            Ensure(typeof(TRequest).IsCollectible, "the actual collectible request reaches the hook");
            Interlocked.Increment(ref _requests);
            return request;
        }

        public TResponse OnResponse<TResponse>(TResponse response, SharpLinkUnaryCallContext context)
        {
            Ensure(typeof(TResponse).IsCollectible, "the actual collectible result reaches the hook");
            Interlocked.Increment(ref _responses);
            return response;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<WeakReference> RetireCompletedDynamicUnaryAsync(
        DynamicHarness harness, string directory, string path, Type service, bool collectibleResult,
        bool observeClient, bool intercepted, CancellationToken ct)
    {
        var clientContext = new PluginLoadContext("dynamic-unary-result-client", directory);
        var registry = ((ISharpLinkTypedInterceptorRegistryProvider)harness.Server).TypedInterceptors;
        var hold = new DynamicUnaryResultHold();
        Guid? holdId = null;
        var interceptor = new QualificationClientInterceptor(observeClient);
        try
        {
            var assembly = clientContext.LoadFromAssemblyPath(path);
            var contract = assembly.GetType("SharpLink.CodecPublicationDrainProvider.IDrainService", throwOnError: true)!;
            var payload = assembly.GetType("SharpLink.CodecPublicationDrainProvider.DrainPayload", throwOnError: true)!;
            Ensure(payload.IsCollectible && harness.Client.RegisterAssembly(assembly).Succeeded,
                "the client registers the actual collectible result type");
            await WaitForRemoteContractManifestAsync(harness.Client, contract);
            var proxy = await PrepareGeneratedServiceAsync(harness.Client, contract);
            if (intercepted)
                harness.Client.TryReplaceInterceptors([interceptor]).RequirePublished();
            var observed = 0;
            using var listener = new ActivityListener
            {
                ShouldListenTo = static source => source.Name == "SharpLink.Client",
                Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.PropagationData,
                SampleUsingParentId = static (ref ActivityCreationOptions<string> _) => ActivitySamplingResult.PropagationData,
                ActivityStopped = activity =>
                {
                    if (activity.DisplayName == "sharplink.rpc" && activity.Status == ActivityStatusCode.Ok)
                        Interlocked.Increment(ref observed);
                }
            };
            if (observeClient)
                ActivitySource.AddActivityListener(listener);
            if (collectibleResult)
            {
                // Keep the server payload hooks installed while the collectible result is pending.
                holdId = registry.Add(SharpLinkInterceptorRegistration.Around(hold));
                var read = (Task<int>)typeof(RuntimeAssemblyIntegrationTests)
                    .GetMethod(nameof(ReadDynamicUnaryEchoAsync), BindingFlags.Static | BindingFlags.NonPublic)!
                    .MakeGenericMethod(payload).Invoke(null, [proxy, contract, Activator.CreateInstance(payload, 37)!, ct])!;
                await hold.Entered.Task.WaitAsync(ct);
                Ensure(!read.IsCompleted, "the generated Unary with a collectible result genuinely suspended");
                hold.Release.TrySetResult();
                Ensure(await read.WaitAsync(ct) == 37, "the original codec returns the collectible value");
            }
            else
            {
                Ensure(!typeof(int).IsCollectible, "the pending scalar result qualifies for pooling");
                var read = InvokeValueTaskAsync<int>(proxy, contract, "BlockAsync", ct).AsTask();
                await ((Task)service.GetProperty("Started")!.GetValue(null)!).WaitAsync(ct);
                Ensure(!read.IsCompleted, "the generated Unary with a scalar result genuinely suspended");
                service.GetMethod("Release")!.Invoke(null, null);
                Ensure(await read.WaitAsync(ct) == 7, "the pooled completion returns the scalar result");
            }
            if (observeClient)
                Ensure(Volatile.Read(ref observed) == 1, "the client must finish observing the pending dynamic result");
            if (intercepted)
            {
                Ensure(interceptor.Calls == 1, "the timed collectible call must traverse the actual client interceptor");
                harness.Client.TryReplaceInterceptors([]).RequirePublished();
            }
            var retired = await harness.Client.UnregisterAssemblyAsync(assembly, TimeSpan.FromSeconds(5), ct);
            Ensure(retired.ReferencesReleased, "the completed Unary releases its original client module lease");
            return new WeakReference(clientContext);
        }
        finally
        {
            try
            {
                if (intercepted)
                    harness.Client.TryReplaceInterceptors([]).RequirePublished();
            }
            finally
            {
                try
                {
                    if (collectibleResult)
                    {
                        hold.Release.TrySetResult();
                        if (holdId is { } id)
                            Ensure(registry.Remove(id), "the server released the pending interceptor");
                    }
                    else
                    {
                        service.GetMethod("Release")!.Invoke(null, null);
                    }
                }
                finally { clientContext.Unload(); }
            }
        }
    }

    private static async Task<int> ReadDynamicUnaryEchoAsync<T>(
        object proxy, Type contract, object payload, CancellationToken ct)
    {
        var value = await InvokeValueTaskAsync<T>(proxy, contract, "EchoAsync", payload, ct);
        return (int)typeof(T).GetProperty("Value")!.GetValue(value)!;
    }

    private sealed class QualificationClientInterceptor(bool awaitNext) : ISharpLinkInterceptor
    {
        private int _calls;
        internal int Calls => Volatile.Read(ref _calls);

        public ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
            TRequest request, SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next)
        {
            Interlocked.Increment(ref _calls);
            return awaitNext ? AwaitOnceAsync(next.InvokeAsync(request)) : next.InvokeAsync(request);
        }

        private static async ValueTask<TResponse> AwaitOnceAsync<TResponse>(
            ValueTask<TResponse> result)
            => await result.ConfigureAwait(false);
    }

    private sealed class DynamicUnaryResultHold : ISharpLinkInterceptor
    {
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
            TRequest request, SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(context.CancellationToken);
            return await next.InvokeAsync(request);
        }
    }
}
