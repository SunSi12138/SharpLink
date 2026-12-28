using System.Reflection;
using System.Runtime.Loader;
using System.Threading.Tasks.Sources;
using System.Collections.Frozen;
using Microsoft.Extensions.DependencyInjection;

namespace SharpLink.IntegrationTests;

public sealed partial class RuntimeAssemblyIntegrationTests
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<TrackedWeakReferences> LoadInvokeUnregisterAndUnloadAsync(bool suspendServerInterceptor)
    {
        await using var harness = await DynamicHarness.CreateAsync();
        using var plugin = PluginBundle.Load("dynamic-unload");
        await RegisterAllAsync(harness, plugin);
        object? proxy = await PrepareGeneratedServiceAsync(harness.Client, plugin.ContractType);
        Ensure(InvokeProbeBlocking(proxy, plugin.ContractType) == 10, "ALC probe call");
        var payloadType = plugin.GetContractType("SharpLink.DynamicPlugin.DynamicPayload");
        var payload = Activator.CreateInstance(payloadType)!;
        payloadType.GetProperty("Value")!.SetValue(payload, 5);
        payloadType.GetProperty("Label")!.SetValue(payload, "alc-sharppack");
        payloadType.GetProperty("Parent")!.SetValue(payload, payload);
        ((System.Collections.IList)payloadType.GetProperty("Values")!.GetValue(payload)!).Add(7);
        var hold = suspendServerInterceptor ? new RegisteredServerInterceptorHold() : null;
        if (hold is not null)
            harness.Server.TryReplaceInterceptors([hold]).RequirePublished();
        var invocation = InvokeValueTaskAsync<int>(
            proxy, plugin.ContractType, "UsePayloadAsync", payload, CancellationToken.None);
        if (hold is not null)
        {
            try
            {
                await hold.Registered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Ensure(!invocation.IsCompleted, "the old interceptor still owns the pending plugin invocation");
                harness.Server.TryReplaceInterceptors([]).RequirePublished();
            }
            finally { hold.Release.TrySetResult(); }
        }
        Ensure(await invocation == 25, "ALC SharpPack payload call");
        var tracked = CapturePluginRuntimeObjects(harness.Client, plugin.ContractAssembly);
        if (hold is not null)
        {
            Ensure(hold.Consumptions == 1, "the composed server invocation must consume the middleware exactly once");
            tracked.Add("RetiredServerInterceptor", hold);
        }
        hold = null;
        tracked.Add("PreparedGeneratedService", proxy);
        tracked.Add("ContractAssembly", plugin.ContractAssembly);
        tracked.Add("ServiceAssembly", plugin.ServiceAssembly);
        tracked.Add("ContractType", plugin.ContractType);
        tracked.Add("PayloadType", payloadType);
        payload = null;
        payloadType = null!;
        proxy = null;
        Ensure((await harness.Server.UnregisterAssemblyAsync(
            plugin.ServiceAssembly,
            TimeSpan.FromSeconds(2))).ReferencesReleased, "ALC service release");
        Ensure((await harness.Server.UnregisterAssemblyAsync(
            plugin.ContractAssembly,
            TimeSpan.FromSeconds(2))).ReferencesReleased, "ALC server contract release");
        Ensure((await harness.Client.UnregisterAssemblyAsync(
            plugin.ContractAssembly,
            TimeSpan.FromSeconds(2))).ReferencesReleased, "ALC client contract release");
        tracked.Add("AssemblyLoadContext", plugin.Unload());
        return tracked;
    }

    private sealed class RegisteredServerInterceptorHold : ISharpLinkInterceptor
    {
        internal readonly TaskCompletionSource Registered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _consumptions;
        internal int Consumptions => Volatile.Read(ref _consumptions);

        public ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
            TRequest request, SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next)
            => new PendingResponse<TResponse>(this).Start(request, context, next);

        // Return this source directly so only the composed server invocation can consume it.
        private sealed class PendingResponse<TResponse>(RegisteredServerInterceptorHold owner) : IValueTaskSource<TResponse>
        {
            private ManualResetValueTaskSourceCore<TResponse> _result = new() { RunContinuationsAsynchronously = true };

            internal ValueTask<TResponse> Start<TRequest>(
                TRequest request, SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next)
            {
                _ = ResumeAsync(request, context, next);
                return new ValueTask<TResponse>(this, _result.Version);
            }

            private async Task ResumeAsync<TRequest>(
                TRequest request, SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next)
            {
                try
                {
                    await owner.Release.Task.WaitAsync(context.CancellationToken).ConfigureAwait(false);
                    var response = await next.InvokeAsync(request).ConfigureAwait(false);
                    _result.SetResult(response);
                }
                catch (Exception exception) { _result.SetException(exception); }
            }

            public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
            {
                _result.OnCompleted(continuation, state, token, flags);
                owner.Registered.TrySetResult();
            }

            public ValueTaskSourceStatus GetStatus(short token) => _result.GetStatus(token);

            public TResponse GetResult(short token)
            {
                Interlocked.Increment(ref owner._consumptions);
                return _result.GetResult(token);
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<WeakReference> ExecuteDynamicStreamExitAndUnloadAsync(string exitMode)
    {
        await using var harness = await DynamicHarness.CreateAsync();
        using var plugin = PluginBundle.Load($"api4-stream-exit-{exitMode}");
        await RegisterAllAsync(harness, plugin);
        object? proxy = await PrepareGeneratedServiceAsync(harness.Client, plugin.ContractType);

        if (string.Equals(exitMode, "normal", StringComparison.Ordinal))
        {
            Ensure((await CollectAsync(InvokeStream(
                    proxy,
                    plugin.ContractType,
                    "ServerStreamAsync",
                    3,
                    CancellationToken.None))).SequenceEqual([0, 1, 2]),
                "normal API 4 dynamic stream completes");
        }
        else if (string.Equals(exitMode, "service-exception", StringComparison.Ordinal))
        {
            try
            {
                _ = await CollectAsync(InvokeStream(
                    proxy,
                    plugin.ContractType,
                    "ThrowingServerStreamAsync",
                    CancellationToken.None));
                throw new Exception("assert failed: dynamic service stream must fail");
            }
            catch (SharpLinkException exception)
            {
                Ensure(exception.Code == SharpLinkErrorCode.Internal,
                    "dynamic service stream exception maps to Internal");
            }
        }
        else if (string.Equals(exitMode, "cancellation-before-first", StringComparison.Ordinal))
        {
            using var cancellation = new CancellationTokenSource();
            await using var enumerator = InvokeStream(
                    proxy,
                    plugin.ContractType,
                    "ServerStreamAsync",
                    int.MaxValue,
                    cancellation.Token)
                .GetAsyncEnumerator();
            cancellation.Cancel();
            var cancelled = false;
            try
            {
                _ = await enumerator.MoveNextAsync();
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
            }
            Ensure(cancelled,
                "API 4 dynamic stream cancellation before the first item reaches the caller");
        }
        else
        {
            using var cancellation = new CancellationTokenSource();
            var token = string.Equals(exitMode, "cancellation-mid-stream", StringComparison.Ordinal)
                ? cancellation.Token
                : CancellationToken.None;
            await using var enumerator = InvokeStream(
                    proxy,
                    plugin.ContractType,
                    "ServerStreamAsync",
                    int.MaxValue,
                    token)
                .GetAsyncEnumerator();
            Ensure(await enumerator.MoveNextAsync(),
                $"API 4 dynamic stream '{exitMode}' starts before exit");
            if (string.Equals(exitMode, "cancellation-mid-stream", StringComparison.Ordinal))
            {
                cancellation.Cancel();
                var cancelled = false;
                try
                {
                    _ = await enumerator.MoveNextAsync();
                }
                catch (OperationCanceledException)
                {
                    cancelled = true;
                }
                Ensure(cancelled,
                    "API 4 dynamic stream cancellation after the first item reaches the caller");
            }
            else
                Ensure(string.Equals(exitMode, "consumer-break", StringComparison.Ordinal),
                    $"unknown dynamic stream exit mode '{exitMode}'");
        }

        if (!string.Equals(exitMode, "cancellation-before-first", StringComparison.Ordinal))
        {
            // Consumer disposal publishes abandonment locally and sends Cancel, but remote iterator
            // finalization remains asynchronous. Do not turn scheduler/transport latency into a
            // per-round two-second contract; the enclosing integration test timeout still catches
            // a genuinely lost cancellation or stuck server iterator.
            await plugin.GetStaticTask("ServerStreamDisposed");
        }
        proxy = null;
        var service = await harness.Server.UnregisterAssemblyAsync(
            plugin.ServiceAssembly,
            TimeSpan.FromSeconds(2));
        Ensure(service.ReferencesReleased,
            $"API 4 dynamic stream '{exitMode}' releases its service module before dependants");
        var serverContract = await harness.Server.UnregisterAssemblyAsync(
            plugin.ContractAssembly,
            TimeSpan.FromSeconds(2));
        var clientContract = await harness.Client.UnregisterAssemblyAsync(
            plugin.ContractAssembly,
            TimeSpan.FromSeconds(2));
        Ensure(serverContract.ReferencesReleased && clientContract.ReferencesReleased,
            $"API 4 dynamic stream '{exitMode}' releases all module references");
        EnsureClientAndServerCountersAreZero(harness, $"API 4 dynamic stream '{exitMode}'");
        return plugin.Unload();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<WeakReference> RejectConflictingApi4AssemblyAndUnloadAsync()
    {
        await using var harness = await DynamicHarness.CreateAsync();
        using var accepted = PluginBundle.Load("api4-registration-accepted", loadService: false);
        var rejected = PluginBundle.Load("api4-registration-rejected", loadService: false);
        Ensure(harness.Client.RegisterAssembly(accepted.ContractAssembly).Succeeded,
            "first API 4 dynamic contract registers");
        var conflict = harness.Client.RegisterAssembly(rejected.ContractAssembly);
        Ensure(!conflict.Succeeded &&
               conflict.Error?.Code == SharpLinkAssemblyRegistrationErrorCode.ContractConflict,
            "conflicting API 4 dynamic contract is rejected before publication");
        var weakContext = rejected.Unload();
        Ensure((await harness.Client.UnregisterAssemblyAsync(
            accepted.ContractAssembly,
            TimeSpan.FromSeconds(2))).ReferencesReleased,
            "accepted API 4 contract releases after conflict verification");
        return weakContext;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<WeakReference> RegisterRemoveAndUnloadMultiClusterPluginAsync()
    {
        var plugin = PluginBundle.Load("multi-cluster-runtime-remove", loadService: false);
        await using var client = SharpLinkMultiClusterClientBuilder.Create().DisableRequestTimeout()
            .AddCluster(
                "plugins",
                child => child.UseTcp(IPAddress.Loopback.ToString(), 1),
                slot => slot.AllowDynamicContracts = true)
            .Build();
        Ensure(client.RegisterAssembly("plugins", plugin.ContractAssembly).Succeeded,
            "runtime-remove setup registration");
        PreparedMultiClusterProxy? proxy = CreatePreparedMultiClusterProxy(client, plugin.ContractType);
        Ensure(plugin.ContractType.IsInstanceOfType(proxy.Service), "runtime-remove setup generated local proxy");

        var removal = await client.RemoveClusterAsync("plugins", TimeSpan.FromSeconds(2));
        Ensure(removal is { Succeeded: true, ReferencesReleased: true, ForcedStop: false },
            "runtime-remove child cleanup must complete before unloading the plugin context");
        proxy = null;
        return plugin.Unload();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static TrackedWeakReferences CapturePluginRuntimeObjects(
        ISharpLinkClient client,
        Assembly contractAssembly)
    {
        const BindingFlags instanceFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var tracked = new TrackedWeakReferences();
        var runtimeContext = (IRpcRuntimeContext)client.GetType()
            .GetProperty("RuntimeContext", instanceFlags)!
            .GetValue(client)!;
        var registrations = runtimeContext.GetType()
            .GetField("_manifestRegistrations", instanceFlags)!
            .GetValue(runtimeContext) as System.Collections.IEnumerable
            ?? throw new InvalidOperationException("Runtime Manifest registrations were not enumerable.");
        foreach (var registration in registrations)
        {
            var registrationType = registration!.GetType();
            var manifest = (ISharpLinkGeneratedAssemblyManifest)registrationType
                .GetProperty("Manifest", instanceFlags)!
                .GetValue(registration)!;
            if (!ReferenceEquals(manifest.OwnerAssembly, contractAssembly))
                continue;

            tracked.Add("Manifest", manifest);
            tracked.Add("ManifestType", manifest.GetType());
            var scopes = (Array)registrationType.GetField("_scopes", instanceFlags)!.GetValue(registration)!;
            foreach (var scope in scopes)
            {
                tracked.Add("AdapterScope", scope!);
                var serializerContext = scope!.GetType().GetField("_context", instanceFlags)!.GetValue(scope);
                if (serializerContext is not null)
                    tracked.Add("SharpPackSerializerContext", serializerContext);
            }

            var codecs = registrationType.GetProperty("Codecs", instanceFlags)!.GetValue(registration)
                as System.Collections.IEnumerable
                ?? throw new InvalidOperationException("Manifest Codec registrations were not enumerable.");
            foreach (var pair in codecs)
            {
                var pairType = pair!.GetType();
                tracked.Add("CodecTargetType", pairType.GetProperty("Key")!.GetValue(pair)!);
                var codecRegistration = pairType.GetProperty("Value")!.GetValue(pair)!;
                var codecRegistrationType = codecRegistration.GetType();
                tracked.Add("GeneratedCodecFactory",
                    codecRegistrationType.GetProperty("Factory", instanceFlags)!.GetValue(codecRegistration)!);
                var preparedCodec = codecRegistrationType
                    .GetField("_preparedCodec", instanceFlags)!
                    .GetValue(codecRegistration);
                if (preparedCodec is not null)
                    tracked.Add("PreparedCodec", preparedCodec);
            }
        }
        Ensure(tracked.Count >= 7, "plugin runtime Adapter state was captured before unregister");
        return tracked;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int InvokeProbeBlocking(object proxy, Type contractType)
        => InvokeValueTaskAsync<int>(
                proxy,
                contractType,
                "UnaryAsync",
                9,
                CancellationToken.None)
            .AsTask()
            .GetAwaiter()
            .GetResult();

    private static async Task RegisterAllAsync(DynamicHarness harness, PluginBundle plugin)
    {
        var client = harness.Client.RegisterAssembly(plugin.ContractAssembly);
        Ensure(client.Succeeded, $"client contract registration: {client.Error}");
        Ensure(harness.Server.RegisterAssembly(plugin.ContractAssembly).Succeeded, "server contract registration");
        Ensure(harness.Server.RegisterAssembly(plugin.ServiceAssembly).Succeeded, "server service registration");
        await WaitForRemoteContractManifestAsync(harness.Client, plugin.ContractType);
    }

    private static void EnsureReplacementReleased(
        SharpLinkAssemblyReplacementResult result,
        string name)
        => Ensure(result.Succeeded &&
                  result.ReferencesReleased &&
                  result.RemainingCalls == 0 &&
                  result.RemainingStreams == 0,
            $"{name} publishes atomically and releases every old module counter: {result.Error}");

    private static void EnsureUnregisterReleased(
        SharpLinkAssemblyUnregisterResult result,
        string name)
        => Ensure(result.ReferencesReleased &&
                  result.RemainingCalls == 0 &&
                  result.RemainingStreams == 0,
            $"{name} releases every module counter");

    private static void EnsureClientAndServerCountersAreZero(
        DynamicHarness harness,
        string name)
    {
        var client = (SharpLinkClient)harness.Client;
        var serverActiveCalls =
            ServerCallAdmissionDiagnostics.ActiveCallCount(harness.Server);
        Ensure(client.PendingCallCount == 0 &&
               client.ActiveClientCallCount == 0 &&
               client.ActiveClientStreamCount == 0 &&
               serverActiveCalls == 0,
            $"{name} leaves client pending/call/stream and server call counters at zero; " +
            $"pending={client.PendingCallCount}, calls={client.ActiveClientCallCount}, " +
            $"streams={client.ActiveClientStreamCount}, serverCalls={serverActiveCalls}");
    }

    private static ClientAssemblyRegistry GetClientAssemblyRegistry(ISharpLinkClient client)
        => (ClientAssemblyRegistry)(typeof(SharpLinkClient)
            .GetField("_assemblyRegistry", BindingFlags.Instance | BindingFlags.NonPublic)?
            .GetValue(client)
            ?? throw new InvalidOperationException("Client assembly registry was not found."));

    private static SharpLinkDynamicModule GetDynamicModule(object owner, Assembly assembly)
    {
        if (owner is ISharpLinkClient client)
        {
            var registry = GetClientAssemblyRegistry(client);
            return registry.DynamicModules.TryGetValue(assembly, out var module)
                ? module
                : throw new InvalidOperationException(
                    $"Dynamic module was not found for '{assembly.FullName}'.");
        }

        var modules = owner.GetType().GetField(
                "_dynamicModules",
                BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(owner)
            as System.Collections.IDictionary
            ?? throw new InvalidOperationException("Dynamic module registry was not found.");
        return modules[assembly] as SharpLinkDynamicModule
            ?? throw new InvalidOperationException(
                $"Dynamic module was not found for '{assembly.FullName}'.");
    }

    private static async Task WaitForRemoteContractManifestAsync(
        ISharpLinkClient client,
        Type contractType)
    {
        var module = GetDynamicModule(client, contractType.Assembly);
        var contract = module.Manifest.Contracts.Single(candidate =>
            ReferenceEquals(candidate.ContractType, contractType));
        var expectedHash = module.Manifest.RpcAssemblyHash;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        await client.WaitForRemoteContractAsync(contract.ContractId, expectedHash, timeout.Token);
    }

    private static bool HasLocalProxyDescriptor(ISharpLinkClient client, Type contractType)
        => GetClientAssemblyRegistry(client).CaptureProxySnapshot().ContainsKey(contractType);

    private static PreparedGeneratedProxy CreatePreparedGeneratedProxy(
        ISharpLinkClient client, Type contractType, RpcProxyOptions? options = null)
        => (PreparedGeneratedProxy)typeof(RuntimeAssemblyIntegrationTests)
            .GetMethod(nameof(CreatePreparedGeneratedProxyTyped), BindingFlags.Static | BindingFlags.NonPublic)!
            .MakeGenericMethod(contractType).Invoke(null, [client, options])!;

    private static PreparedGeneratedProxy CreatePreparedGeneratedProxyTyped<T>(
        ISharpLinkClient client, RpcProxyOptions? options) where T : IService
    {
        var proxy = client.CreateProxy<T>(options);
        var manifest = GetDynamicModule(client, typeof(T).Assembly).Manifest;
        var contract = manifest.Contracts.Single(item => item.ContractType == typeof(T));
        return new(proxy.Service, contract.ContractId, proxy.PrepareAsync);
    }

    private sealed record PreparedGeneratedProxy(object Service, long ContractId,
        Func<TimeSpan, CancellationToken, ValueTask> Prepare)
    {
        internal ValueTask PrepareAsync(CancellationToken ct = default) => Prepare(TimeSpan.FromSeconds(5), ct);
    }

    private static async ValueTask<object> PrepareGeneratedServiceAsync(ISharpLinkClient client, Type contractType)
    {
        var proxy = CreatePreparedGeneratedProxy(client, contractType);
        await proxy.PrepareAsync();
        return proxy.Service;
    }

    private static ValueTask<T> InvokeValueTaskAsync<T>(
        object proxy,
        Type contractType,
        string methodName,
        params object?[] arguments)
        => (ValueTask<T>)(contractType.GetMethod(methodName)!.Invoke(proxy, arguments) ??
            throw new InvalidOperationException($"{methodName} returned null."));

    private static ValueTask InvokeValueTaskAsync(
        object proxy,
        Type contractType,
        string methodName,
        params object?[] arguments)
        => (ValueTask)(contractType.GetMethod(methodName)!.Invoke(proxy, arguments) ??
            throw new InvalidOperationException($"{methodName} returned null."));

    private static IAsyncEnumerable<int> InvokeStream(
        object proxy,
        Type contractType,
        string methodName,
        params object?[] arguments)
        => (IAsyncEnumerable<int>)(contractType.GetMethod(methodName)!.Invoke(proxy, arguments) ??
            throw new InvalidOperationException($"{methodName} returned null."));

    private static async IAsyncEnumerable<int> Values(params int[] values)
    {
        for (var index = 0; index < values.Length; index++)
        {
            yield return values[index];
            await Task.Yield();
        }
    }

    private static async IAsyncEnumerable<int> BlockingValues(
        TaskCompletionSource started,
        Task release,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        _ = cancellationToken;
        started.TrySetResult();
        await release.ConfigureAwait(false);
        yield return 1;
    }

    private static async Task<int[]> CollectAsync(IAsyncEnumerable<int> values)
    {
        var result = new List<int>();
        await foreach (var value in values.ConfigureAwait(false))
            result.Add(value);
        return [.. result];
    }

    private static async Task EnsureDrainingStreamAsync(IAsyncEnumerable<int> stream, string name)
    {
        try
        {
            _ = await CollectAsync(stream);
            throw new Exception($"assert failed: {name} must fail after module release");
        }
        catch (SharpLinkException exception)
        {
            Ensure(exception.Code == SharpLinkErrorCode.Unavailable, $"{name} draining error code");
            Ensure(exception.Message.Contains("module is draining", StringComparison.Ordinal),
                $"{name} draining diagnostic");
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = Stopwatch.GetTimestamp() + (long)(Stopwatch.Frequency * 3d);
        while (!condition())
        {
            if (Stopwatch.GetTimestamp() >= deadline)
                throw new TimeoutException("Condition was not reached within three seconds.");
            await Task.Delay(10);
        }
    }

    private static async Task<ISharpLinkMultiClusterClient> CreateDynamicMultiClusterClientAsync(int port)
    {
        var client = SharpLinkMultiClusterClientBuilder.Create().DisableRequestTimeout()
            .AddCluster("plugins", child => child.UseTcp(IPAddress.Loopback.ToString(), port),
                slot => slot.AllowDynamicContracts = true)
            .Build();
        await client.ConnectAsync();
        return client;
    }

    private static async Task RegisterMultiClusterPluginAsync(
        DynamicHarness harness,
        ISharpLinkMultiClusterClient client,
        PluginBundle plugin)
    {
        Ensure(harness.Server.RegisterAssembly(plugin.ContractAssembly).Succeeded,
            "multi-cluster server contract registration");
        Ensure(harness.Server.RegisterAssembly(plugin.ServiceAssembly).Succeeded,
            "multi-cluster server service registration");
        Ensure(client.RegisterAssembly("plugins", plugin.ContractAssembly).Succeeded,
            "multi-cluster client contract registration");

        await WaitForRemoteContractManifestAsync(
            ReadDynamicMultiClusterChild(client), plugin.ContractType);
    }

    private static SharpLinkClient ReadDynamicMultiClusterChild(ISharpLinkMultiClusterClient client)
        => (SharpLinkClient)ReadMultiClusterSnapshot(client).Clusters[new SharpLinkClusterKey("plugins")].Client;

    private static MultiClusterSnapshot ReadMultiClusterSnapshot(ISharpLinkMultiClusterClient client)
        => (MultiClusterSnapshot)typeof(SharpLinkMultiClusterClient)
            .GetField("_snapshot", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(client)!;

    private static async Task UnregisterMultiClusterPluginAsync(DynamicHarness harness, PluginBundle plugin)
    {
        Ensure((await harness.Server.UnregisterAssemblyAsync(
            plugin.ServiceAssembly, TimeSpan.FromSeconds(2))).ReferencesReleased,
            "multi-cluster server service release");
        Ensure((await harness.Server.UnregisterAssemblyAsync(
            plugin.ContractAssembly, TimeSpan.FromSeconds(2))).ReferencesReleased,
            "multi-cluster server contract release");
    }

    private static async Task EnsureCancelledAsync(Task task, string name)
    {
        try
        {
            await task;
        }
        catch (OperationCanceledException)
        {
            return;
        }
        throw new Exception($"assert failed: {name} should observe caller cancellation");
    }

    private static async Task<SharpLinkAssemblyUnregisterResult> UnregisterWhenReplacementPublishesAsync(
        ISharpLinkMultiClusterClient client,
        Assembly assembly)
    {
        var deadline = Stopwatch.GetTimestamp() + (long)(Stopwatch.Frequency * 3d);
        while (true)
        {
            try
            {
                return await client.UnregisterAssemblyAsync("plugins", assembly, TimeSpan.FromSeconds(2));
            }
            catch (InvalidOperationException) when (Stopwatch.GetTimestamp() < deadline)
            {
                await Task.Delay(10);
            }
        }
    }

    private static void Ensure(bool condition, string message)
    {
        if (!condition)
            throw new Exception($"assert failed: {message}");
    }

    private static bool ContainsMessage(Exception exception, string message)
    {
        if (exception.Message == message)
            return true;
        if (exception is AggregateException aggregate)
        {
            foreach (var inner in aggregate.InnerExceptions)
                if (ContainsMessage(inner, message))
                    return true;
            return false;
        }
        return exception.InnerException is { } nested && ContainsMessage(nested, message);
    }
}
