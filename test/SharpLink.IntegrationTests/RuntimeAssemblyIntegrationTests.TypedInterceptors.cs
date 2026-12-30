using System.Reflection;
using System.Threading.Tasks.Sources;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed partial class RuntimeAssemblyIntegrationTests
{
    [Test]
    [NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public async Task TypedLocalOutputKeepsItsDynamicModuleUntilPhysicalDisposal(bool deadline)
    {
        var clock = new ManualTimeProvider();
        await using var harness = await DynamicHarness.CreateAsync(clientTimeProvider: deadline ? clock : null);
        using var plugin = PluginBundle.Load("typed-output-physical");
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var callCancellation = new CancellationTokenSource();
        await RegisterAllAsync(harness, plugin);
        var proxy = await PrepareGeneratedServiceAsync(harness.Client, plugin.ContractType);
        var module = GetDynamicModule(harness.Client, plugin.ContractAssembly);
        var held = new HeldTypedOutput();
        var registry = ((ISharpLinkTypedInterceptorRegistryProvider)harness.Client).TypedInterceptors;
        var id = registry.Add(SharpLinkInterceptorRegistration.Around<int, IAsyncEnumerable<int>>(new LocalTypedStream(held).InvokeAsync));
        // Streaming has no implicit Unary timeout; the alternate method declares a deadline.
        var method = deadline ? "TimedServerStreamAsync" : "ServerStreamAsync";
        await using var enumerator = InvokeStream(proxy, plugin.ContractType, method, 1,
            deadline ? CancellationToken.None : callCancellation.Token).GetAsyncEnumerator();
        var move = enumerator.MoveNextAsync().AsTask();

        try
        {
            await held.Registered.Task.WaitAsync(guard.Token);
            Ensure(!move.IsCompleted && module.RemainingStreams == 1, "a typed short circuit is really pending");
            if (deadline)
                clock.Advance(TimeSpan.FromSeconds(1));
            else
                callCancellation.Cancel();
            try
            {
                _ = await move.WaitAsync(guard.Token);
                throw new InvalidOperationException("the public move should terminate before its physical source");
            }
            catch (SharpLinkException failure) when (deadline && failure.Code == SharpLinkErrorCode.DeadlineExceeded) { }
            catch (OperationCanceledException) when (!deadline && callCancellation.IsCancellationRequested) { }

            registry.Remove(id);
            var before = await harness.Client.UnregisterAssemblyAsync(plugin.ContractAssembly, TimeSpan.Zero, guard.Token);
            Ensure(!before.ReferencesReleased && module.RemainingStreams == 1 &&
                   held.Consumptions == 0 && held.DisposeCalls == 0 &&
                   ((ISharpLinkClientDrainInspector)harness.Client).ActiveCallCount == 0,
                "logical stop precedes move consumption and leaves the dynamic module owned");
            held.Complete();
            await held.Disposing.Task.WaitAsync(guard.Token);
            Ensure(held.Consumptions == 1 && held.DisposeCalls == 1 && module.RemainingStreams == 1,
                "the source is consumed once before asynchronous disposal begins");
        }
        finally
        {
            held.Complete();
            held.ReleaseDisposal.TrySetResult();
            // On an assertion failure, join the real Move before disposing the consumer.
            try { _ = await move.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch { }
        }

        await module.WaitForDrainAsync().WaitAsync(guard.Token);
        Ensure(module.RemainingStreams == 0 && module.RemainingCalls == 0 && held.DisposeCalls == 1,
            "the final physical disposal releases the last module owner");
        EnsureUnregisterReleased(await harness.Server.UnregisterAssemblyAsync(plugin.ServiceAssembly,
            TimeSpan.FromSeconds(5), guard.Token), "server was not used by the short circuit");
        EnsureUnregisterReleased(await harness.Server.UnregisterAssemblyAsync(plugin.ContractAssembly,
            TimeSpan.FromSeconds(5), guard.Token), "server contract after local typed output");
    }

    [Test]
    [NotInParallel]
    public async Task RemovingExactTypedRegistrationsDoesNotRootCollectiblePayloadTypes()
    {
        await using var harness = await DynamicHarness.CreateAsync();
        var weak = await InvokeExactTypedAndUnloadAsync(harness);
        for (var i = 0; i < 20 && weak.IsAlive; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            await Task.Delay(20);
        }
        Ensure(!weak.IsAlive, "typed shape caches and prior snapshots release collectible keys on live Client and Server");
        EnsureClientAndServerCountersAreZero(harness, "typed collectible route");
        GC.KeepAlive(harness);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<WeakReference> InvokeExactTypedAndUnloadAsync(DynamicHarness harness)
    {
        using var plugin = PluginBundle.Load("typed-exact-collectible");
        await RegisterAllAsync(harness, plugin);
        var proxy = await PrepareGeneratedServiceAsync(harness.Client, plugin.ContractType);
        var payloadType = plugin.GetContractType("SharpLink.DynamicPlugin.DynamicPayload");
        var payload = Activator.CreateInstance(payloadType)!;
        payloadType.GetProperty("Value")!.SetValue(payload, 9);
        payloadType.GetProperty("Parent")!.SetValue(payload, payload);
        var subjects = new ExactCollectibleHits();
        var factory = typeof(RuntimeAssemblyIntegrationTests).GetMethod(nameof(CreateTypedCollectibleRegistration),
            BindingFlags.Static | BindingFlags.NonPublic)!;
        Ensure(payloadType.IsCollectible && proxy.GetType().IsCollectible, "uses generated collectible payloads on real TCP");
        var entry = (SharpLinkInterceptorRegistration)factory.MakeGenericMethod(payloadType).Invoke(null, [subjects])!;
        var clientRegistry = ((ISharpLinkTypedInterceptorRegistryProvider)harness.Client).TypedInterceptors;
        var serverRegistry = ((ISharpLinkTypedInterceptorRegistryProvider)harness.Server).TypedInterceptors;
        var cid = clientRegistry.Add(entry);
        var sid = serverRegistry.Add(entry);

        // Keep nonempty, unrelated plans when the exact registrations are removed.
        clientRegistry.Add(SharpLinkInterceptorRegistration.Around(new LocalDiagnosticForward()));
        serverRegistry.Add(SharpLinkInterceptorRegistration.Around(new LocalDiagnosticForward()));
        Ensure(await InvokeValueTaskAsync<int>(proxy, plugin.ContractType, "UsePayloadAsync", payload, CancellationToken.None) == 9 &&
              subjects.Count == 2, "the exact collectible entry really matches once on each endpoint");
        Ensure(clientRegistry.Remove(cid) && serverRegistry.Remove(sid),
            "only the targeted registrations are retired");
        EnsureUnregisterReleased(await harness.Server.UnregisterAssemblyAsync(plugin.ServiceAssembly, TimeSpan.FromSeconds(5)), "typed service");
        EnsureUnregisterReleased(await harness.Server.UnregisterAssemblyAsync(plugin.ContractAssembly, TimeSpan.FromSeconds(5)), "typed server contract");
        EnsureUnregisterReleased(await harness.Client.UnregisterAssemblyAsync(plugin.ContractAssembly, TimeSpan.FromSeconds(5)), "typed client contract");
        return plugin.Unload();
    }

    private static SharpLinkInterceptorRegistration CreateTypedCollectibleRegistration<T>(ExactCollectibleHits count)
        => SharpLinkInterceptorRegistration.Request<T>(new CollectibleTypedRequest<T>(count).OnRequest);

    private sealed class ExactCollectibleHits
    {
        internal int Count;
    }

    private sealed class CollectibleTypedRequest<T>(ExactCollectibleHits count)
    {
        public T OnRequest(T request, SharpLinkUnaryCallContext context)
        {
            Interlocked.Increment(ref count.Count);
            return request;
        }
    }

    private sealed class LocalDiagnosticForward : ISharpLinkInterceptor
    {
        public ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(TRequest request, SharpLinkUnaryCallContext context,
            SharpLinkUnaryNext<TRequest, TResponse> next) => next.InvokeAsync(request);
    }

    private sealed class LocalTypedStream(HeldTypedOutput output)
    {
        public ValueTask<IAsyncEnumerable<int>> InvokeAsync(int request, SharpLinkUnaryCallContext context,
            SharpLinkUnaryNext<int, IAsyncEnumerable<int>> next) => ValueTask.FromResult<IAsyncEnumerable<int>>(output);
    }

    private sealed class HeldTypedOutput : IAsyncEnumerable<int>, IAsyncEnumerator<int>, IValueTaskSource<bool>
    {
        private ManualResetValueTaskSourceCore<bool> _move = new() { RunContinuationsAsynchronously = true };
        private int _completed;
        internal int Consumptions;
        internal int DisposeCalls;

        internal TaskCompletionSource Registered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Disposing { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ReleaseDisposal { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Current => 1;
        public IAsyncEnumerator<int> GetAsyncEnumerator(CancellationToken cancellationToken = default) => this;
        public ValueTask<bool> MoveNextAsync() => new(this, _move.Version);
        public ValueTaskSourceStatus GetStatus(short token) => _move.GetStatus(token);
        public bool GetResult(short token)
        {
            Interlocked.Increment(ref Consumptions);
            return _move.GetResult(token);
        }

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        {
            _move.OnCompleted(continuation, state, token, flags);
            Registered.TrySetResult();
        }

        internal void Complete()
        {
            if (Interlocked.Exchange(ref _completed, 1) == 0)
                _move.SetResult(true);
        }

        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref DisposeCalls);
            Ensure(Consumptions == 1, "Dispose must follow the last actual MoveNext exit");
            Disposing.TrySetResult();
            return new ValueTask(ReleaseDisposal.Task);
        }
    }
}
