using System.Reflection;
using System.Threading.Tasks.Sources;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed partial class RuntimeAssemblyIntegrationTests
{
    [Test]
    [NotInParallel]
    [Arguments(true, false)]
    [Arguments(false, false)]
    [Arguments(true, true)]
    [Arguments(false, true)]
    public Task DynamicClientModuleWaitsForThePhysicalInterceptorAfterDeadline(bool typed, bool systemClock)
        => CheckTimedClientPhysicalStageAsync(typed, systemClock, readAfterRetirement: false);

    [Test]
    [NotInParallel]
    public Task DynamicClientModuleDrainsWithThePublicDeadlineUnread()
        => CheckTimedClientPhysicalStageAsync(typed: true, systemClock: false, readAfterRetirement: true);

    private static async Task CheckTimedClientPhysicalStageAsync(bool typed, bool systemClock, bool readAfterRetirement)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var weak = await RetireTimedClientWithPhysicalStageAsync(typed, systemClock, readAfterRetirement, budget.Token)
            .ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        for (var attempt = 0; weak.IsAlive && attempt < 24; attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            if (weak.IsAlive)
                await Task.Delay(25, budget.Token);
        }
        Ensure(!weak.IsAlive, "the collectible Client module must unload after its late source is consumed");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<WeakReference> RetireTimedClientWithPhysicalStageAsync(
        bool typed, bool systemClock, bool readAfterRetirement, CancellationToken ct)
    {
        var clock = systemClock ? null : new ManualTimeProvider();
        await using var harness = await DynamicHarness.CreateAsync(clientTimeProvider: clock,
            requestTimeout: TimeSpan.FromSeconds(systemClock ? 2 : 30));
        var directory = GetProjectOutputDirectory("SharpLink.CodecPublicationDrainProvider");
        var path = Path.Combine(directory, "SharpLink.CodecPublicationDrainProvider.dll");
        var serverLoad = new PluginLoadContext("physical-owner-server", directory);
        var clientLoad = new PluginLoadContext("physical-owner-client", directory);
        var source = new HeldClientPhysicalStage();
        try
        {
            var serverAssembly = serverLoad.LoadFromAssemblyPath(path);
            var clientAssembly = clientLoad.LoadFromAssemblyPath(path);
            Ensure(harness.Server.RegisterAssembly(serverAssembly).Succeeded &&
                harness.Client.RegisterAssembly(clientAssembly).Succeeded, "real dynamic contract registration on both endpoints");
            var contract = clientAssembly.GetType("SharpLink.CodecPublicationDrainProvider.IDrainService", true)!;
            var payloadType = clientAssembly.GetType("SharpLink.CodecPublicationDrainProvider.DrainPayload", true)!;
            await WaitForRemoteContractManifestAsync(harness.Client, contract);
            var proxy = await PrepareGeneratedServiceAsync(harness.Client, contract);
            var payload = Activator.CreateInstance(payloadType, 37)!;
            var invoke = typeof(RuntimeAssemblyIntegrationTests)
                .GetMethod(nameof(ReadDynamicUnaryEchoAsync), BindingFlags.Static | BindingFlags.NonPublic)!
                .MakeGenericMethod(payloadType);
            Task<int> Echo() => (Task<int>)invoke.Invoke(null, [proxy, contract, payload, ct])!;
            Ensure(await Echo().WaitAsync(ct) == 37, "warm up the real prepared TCP route before installing the stage");
            var module = GetDynamicModule(harness.Client, clientAssembly);
            Ensure(module.RemainingCalls == 0 && payloadType.IsCollectible, "warm call drained and actual payload is collectible");

            if (typed)
            {
                var binding = clientAssembly.GetType("SharpLink.CodecPublicationDrainProvider.IDrainServiceSharpLinkMethods", true)!
                    .GetProperty("EchoAsync", BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!;
                typeof(RuntimeAssemblyIntegrationTests)
                    .GetMethod(nameof(InstallHeldTypedPhysicalStage), BindingFlags.Static | BindingFlags.NonPublic)!
                    .MakeGenericMethod(binding.GetType().GetGenericArguments())
                    .Invoke(null, [harness.Client, clientAssembly, binding, source]);
            }
            else
                harness.Client.ReplaceInterceptors([new HeldLegacyPhysicalStage(source)]);

            var late = readAfterRetirement
                ? (UnreadEcho)typeof(RuntimeAssemblyIntegrationTests)
                    .GetMethod(nameof(InvokeUnreadEcho), BindingFlags.Static | BindingFlags.NonPublic)!
                    .MakeGenericMethod(payloadType).Invoke(null, [proxy, contract, payload, ct])!
                : null;
            var result = readAfterRetirement ? null : Echo();
            await source.Attached.Task.WaitAsync(ct);
            Ensure(!(late?.IsCompleted() ?? result!.IsCompleted) && source.ConsumedCount == 0 && module.RemainingCalls == 1,
                "the interceptor held a genuine physical source after the actual TCP response");

            clock?.Advance(TimeSpan.FromSeconds(31));
            if (late is not null)
            {
                // Inspect the public receipt without GetResult or AsTask.
                while (!late.IsCompleted())
                    await Task.Delay(1, ct);
                var forced = await harness.Client.UnregisterAssemblyAsync(clientAssembly, TimeSpan.Zero, ct);
                Ensure(!forced.ReferencesReleased && forced.RemainingCalls == 1 && source.ConsumedCount == 0,
                    "bounded retirement must report the live stage even with no public reader");
                while (!source.StageCancellation.IsCancellationRequested)
                    await Task.Delay(1, ct);
                source.Publish();
                await source.Consumed.Task.WaitAsync(ct);
                while (module.State != SharpLinkDynamicModuleState.Released || HasLocalProxyDescriptor(harness.Client, contract))
                    await Task.Delay(1, ct);
                Ensure(module.RemainingCalls == 0 && source.ConsumedCount == 1, "late physical release is independent of the public read");
                await RequireDeadlineAsync(late.Read(), ct);
                return new WeakReference(clientLoad);
            }
            await RequireDeadlineAsync(result!, ct);

            // Inspect publication before allowing any late completion. Await
            // success immediately on the old broken zero-owner path so the
            // failure reports an observed ReferencesReleased, not a race.
            var heldAfterDeadline = module.RemainingCalls;
            var removal = harness.Client.UnregisterAssemblyAsync(clientAssembly, TimeSpan.FromSeconds(12), ct).AsTask();
            while (!removal.IsCompleted && module.State == SharpLinkDynamicModuleState.Running)
                await Task.Delay(1, ct);
            var prematurelyReleased = heldAfterDeadline == 0 && (await removal.WaitAsync(ct)).ReferencesReleased;
            var removalWaited = !removal.IsCompleted;
            Ensure(source.ConsumedCount == 0, "retirement must be observed before physical publication");

            source.Publish();
            await source.Consumed.Task.WaitAsync(ct);
            var retired = await removal.WaitAsync(ct);
            Ensure(retired.ReferencesReleased && module.RemainingCalls == 0 &&
                source.ConsumedCount == 1 && !HasLocalProxyDescriptor(harness.Client, contract),
                "late consumption must release the module exactly once and remove the proxy");
            Ensure(heldAfterDeadline == 1 && removalWaited && !prematurelyReleased,
                $"registry released a still-pending Client stage: typed={typed}, system={systemClock}, " +
                $"remainingAfterDeadline={heldAfterDeadline}, waited={removalWaited}, premature={prematurelyReleased}");
            return new WeakReference(clientLoad);
        }
        finally
        {
            source.Publish();
            if (!typed)
                harness.Client.ReplaceInterceptors([]);
            clientLoad.Unload();
            serverLoad.Unload();
        }
    }

    private static async Task RequireDeadlineAsync(Task<int> result, CancellationToken ct)
    {
        try
        {
            _ = await result.WaitAsync(ct);
            throw new InvalidOperationException("the originally published public result must be DeadlineExceeded");
        }
        catch (SharpLinkException exception) when (exception.Code == SharpLinkErrorCode.DeadlineExceeded) { }
    }

    private sealed record UnreadEcho(Func<bool> IsCompleted, Func<Task<int>> Read);

    private static UnreadEcho InvokeUnreadEcho<T>(object proxy, Type contract, object value, CancellationToken ct)
    {
        var pending = InvokeValueTaskAsync<T>(proxy, contract, "EchoAsync", value, ct);
        return new(() => pending.IsCompleted, ReadAsync);

        async Task<int> ReadAsync()
        {
            var answer = await pending.ConfigureAwait(false);
            return (int)typeof(T).GetProperty("Value")!.GetValue(answer)!;
        }
    }

    private static void InstallHeldTypedPhysicalStage<TRequest, TResult>(
        ISharpLinkClient client, Assembly assembly, SharpLinkTypedMethod<TRequest, TResult> binding,
        HeldClientPhysicalStage source)
    {
        var local = client.GetLocalContract(assembly, binding.Descriptor.ContractId);
        Ensure(client.TryReplaceTypedInterceptors(local, binding,
            new ISharpLinkTypedInterceptor<TRequest, TResult>[] { new HeldTypedPhysicalStage<TRequest, TResult>(source) }).Succeeded,
            "installed the generated typed binding for the dynamically registered contract");
    }

    private static void CheckHeldPhysicalPayload(object? value)
    {
        Ensure(value is not null && value.GetType().IsCollectible &&
            (int)value.GetType().GetProperty("Value")!.GetValue(value)! == 37,
            "physical stage must run after a genuine TCP response with the original collectible payload");
    }

    private sealed class HeldTypedPhysicalStage<TRequest, TResult>(HeldClientPhysicalStage source)
        : ISharpLinkTypedInterceptor<TRequest, TResult>
    {
        public async ValueTask<TResult> InvokeAsync(SharpLinkTypedInvocation<TRequest, TResult> invocation,
            SharpLinkTypedNext<TRequest, TResult> next)
        {
            var result = await next.InvokeAsync().ConfigureAwait(false);
            CheckHeldPhysicalPayload(result);
            source.StageCancellation = invocation.Facts.CancellationToken;
            await source.Value.ConfigureAwait(false);
            return result;
        }
    }

    private sealed class HeldLegacyPhysicalStage(HeldClientPhysicalStage source) : ISharpLinkClientInterceptor
    {
        public async ValueTask<SharpLinkClientInvocationResult> InvokeAsync(
            SharpLinkClientInvocationContext context, SharpLinkClientInvocationDelegate next)
        {
            var result = await next(context).ConfigureAwait(false);
            CheckHeldPhysicalPayload(result.Value);
            await source.Value.ConfigureAwait(false);
            return result;
        }
    }

    private sealed class HeldClientPhysicalStage : IValueTaskSource<bool>
    {
        private ManualResetValueTaskSourceCore<bool> _core = new() { RunContinuationsAsynchronously = true };
        private int _published;
        private int _consumed;
        internal int ConsumedCount => Volatile.Read(ref _consumed);
        internal CancellationToken StageCancellation { get; set; }
        internal TaskCompletionSource Attached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Consumed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal ValueTask<bool> Value => new(this, _core.Version);

        internal void Publish()
        {
            if (Interlocked.Exchange(ref _published, 1) == 0)
                _core.SetResult(true);
        }

        public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        {
            _core.OnCompleted(continuation, state, token, flags);
            Attached.SetResult();
        }

        public bool GetResult(short token)
        {
            Ensure(Interlocked.Increment(ref _consumed) == 1, "late application ValueTask was consumed more than once");
            try { return _core.GetResult(token); }
            finally { Consumed.SetResult(); }
        }
    }
}
