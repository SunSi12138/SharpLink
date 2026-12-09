using Microsoft.Extensions.DependencyInjection;
using System.Reflection;
using System.Threading.Tasks.Sources;

namespace SharpLink.IntegrationTests;

public sealed partial class ServiceLifetimeIntegrationTests
{
    private const int HandlerAmbientMarker = 3;
    private static readonly AsyncLocal<int> SReadyDisposalMarker = new();
    private static readonly FieldInfo SReadyDisposalScope = typeof(ServerCallCancellationState)
        .GetField("_readyServiceScope", BindingFlags.Instance | BindingFlags.NonPublic)!;

    private static SharpLinkServer.ServiceScopePhase? ReadReadyDisposalPhase(ServerCallCancellationState state)
    {
        var scope = (SharpLinkServer.PendingServiceScope)SReadyDisposalScope.GetValue(state)!;
        return scope.Context is null ? null : scope.Phase;
    }

    public enum OwnedDisposalMode { Inline, Pending, Faulting, SuppressesFlow }

    [Test]
    [NotInParallel]
    [Arguments(false, OwnedDisposalMode.Inline)]
    [Arguments(true, OwnedDisposalMode.Inline)]
    [Arguments(false, OwnedDisposalMode.Pending)]
    [Arguments(true, OwnedDisposalMode.Pending)]
    [Arguments(false, OwnedDisposalMode.Faulting)]
    [Arguments(true, OwnedDisposalMode.Faulting)]
    public Task ReadyCallRetainsCapacityAndBindingUntilProviderFault(bool suspendHandler, OwnedDisposalMode ownedMode)
        => VerifyProviderScopeCleanupAsync(suspendHandler, ownedMode);

    [Test]
    [NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public Task ReadyCallConsumesOriginalOwnedDisposalWhenDisposerSuppressesFlow(bool suspendHandler)
        => VerifyProviderScopeCleanupAsync(suspendHandler, OwnedDisposalMode.SuppressesFlow);

    [Test]
    [NotInParallel]
    public Task ReadyCallPreservesOriginalOwnedDisposalFailureWhenProviderSucceeds()
        => VerifyProviderScopeCleanupAsync(suspendHandler: true, OwnedDisposalMode.Faulting, providerFaults: false);

    private async Task VerifyProviderScopeCleanupAsync(bool suspendHandler, OwnedDisposalMode ownedMode,
        bool providerFaults = true)
    {
        var witness = new ProviderCleanupWitness(suspendHandler, ownedMode, providerFaults);
        var mapper = new LeaseTailExceptionMapper(static () => SReadyDisposalMarker.Value);
        using var log = new LeaseTailScopeLogger(static () => SReadyDisposalMarker.Value);
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using var stop = new CancellationTokenSource();
        await using var provider = new ServiceCollection()
            .AddScoped(_ => new GatedProviderResource(witness)).BuildServiceProvider(validateScopes: true);
        var builder = SharpLinkServerBuilder.Create()
            .UseServiceProvider(provider)
            .UseLoggerFactory(log)
            .UseExceptionMapper(mapper)
            .UseRuntime(options =>
            {
                options.FlowControl.MaxConcurrentCallsPerConnection = 1;
                options.FlowControl.MaxConcurrentCallsPerServer = 1;
            })
            .ReplaceService<IReadyProviderScopeProbe>(scope => new ProviderCleanupProbe(scope, witness),
                SharpLinkServiceLifetime.Call)
            .UseTcp(0, IPAddress.Loopback);
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = (SharpLinkServer)builder.Build();
        var serverTask = server.RunUntilStoppedAsync(stop.Token).AsTask();
        await using var client = CreateClient(port);
        await client.ConnectAsync(guard.Token);
        var service = await client.PrepareTestServiceAsync<IReadyProviderScopeProbe>();
        var connection = ServerRegistryTestAccessor.ActiveConnections(server).Values.Single();
        var invocation = service.RunAsync().AsTask();
        SharpLinkCallContextSnapshot? original;
        long id;
        ServerCallCancellationState? handlerOwner = null;
        try
        {
            original = await witness.HandlerEntered.Task.WaitAsync(guard.Token);
            id = connection.LastAcceptedRequestId;
            if (suspendHandler)
            {
                await WaitUntilAsync(() =>
                {
                    if (!connection.CallCancellations.TryGetValue(id, out var owner) ||
                        !owner.HasReadyInvocationForDiagnostics ||
                        ReadReadyDisposalPhase(owner) != SharpLinkServer.ServiceScopePhase.Handler)
                        return false;
                    handlerOwner = owner;
                    return true;
                });
                Ensure(!witness.OwnedEntered.Task.IsCompleted && !invocation.IsCompleted,
                    "the owned service cannot dispose before the genuinely pending handler");
            }
            witness.ReleaseHandler.TrySetResult();
            if (witness.Owned is { } owned)
            {
                var ownedEntry = await witness.OwnedEntered.Task.WaitAsync(guard.Token);
                await owned.Registered.Task.WaitAsync(guard.Token);
                SharpLinkServer.ServiceScopePhase? ownedPhase = witness.SuppressOwnedFlow
                    ? null : SharpLinkServer.ServiceScopePhase.OwnedDisposal;
                await WaitUntilAsync(() => connection.CallCancellations.TryGetValue(id, out var owner) &&
                    ReadReadyDisposalPhase(owner) == ownedPhase);
                Ensure(original is not null && ReferenceEquals(original, ownedEntry.Ambient) && ownedEntry.Marker == 1 &&
                    !witness.ProviderEntered.Task.IsCompleted && owned.Consumptions == 0,
                    "the owned service suspends in the original context before provider cleanup starts");
                if (witness.VerifyHandlerAmbient)
                    Ensure(ownedEntry.InheritedMarker == HandlerAmbientMarker,
                        "owned cleanup inherits the marker written by the pending handler before it awaited");
                Ensure(owned.RegistrationFlowSuppressed == witness.SuppressOwnedFlow,
                    "the already-started source is registered with suppressed flow only on the fallback");
                EnsureCallIsStillOwned("service");
                owned.Release(witness.OwnedFault);
            }
            if (!witness.SuppressOwnedFlow)
            {
                var providerEntry = await witness.ProviderEntered.Task.WaitAsync(guard.Token);
                await witness.Provider.Registered.Task.WaitAsync(guard.Token);
                SharpLinkServer.ServiceScopePhase? providerPhase = witness.OwnedFault is null
                    ? SharpLinkServer.ServiceScopePhase.ProviderDisposal : null;
                await WaitUntilAsync(() => connection.CallCancellations.TryGetValue(id, out var owner) &&
                    ReadReadyDisposalPhase(owner) == providerPhase);
                Ensure(original is not null && ReferenceEquals(original, providerEntry.Ambient) &&
                    providerEntry.Marker == 1 && witness.ServiceDisposals == 1 &&
                    (witness.Owned is null || witness.Owned.Consumptions == 1),
                    "the real Microsoft DI provider sees the owned service's original cleanup context");

                Ensure(witness.Provider.Consumptions == 0, "the provider result is still gated after registration");
                EnsureCallIsStillOwned("provider");

                try
                {
                    _ = await service.ReadFreshAsync().AsTask().WaitAsync(guard.Token);
                    Ensure(false, "a sibling may not reuse the permit while provider disposal is pending");
                }
                catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.ResourceExhausted) { }
                Ensure(!invocation.IsCompleted && witness.ProviderStarts == 1,
                    "rejecting the sibling cannot complete or repeat the provider disposal");
            }

            void EnsureCallIsStillOwned(string phase)
            {
                Ensure(!invocation.IsCompleted && !log.ScopeExited(id).IsCompleted && connection.ActiveCalls == 1 &&
                    server.ActiveCallCountForDiagnostics == 1 && connection.NStudyBindings.Snapshot().Users == 1,
                    $"the suspended {phase} retains the physical call, capacity, binding and log scope");
                if (suspendHandler)
                    Ensure(handlerOwner is not null && handlerOwner.HasReadyInvocationForDiagnostics &&
                        connection.CallCancellations.TryGetValue(id, out var owner) && ReferenceEquals(owner, handlerOwner),
                        $"the suspended {phase} still belongs to the original handler's ready owner");
            }
        }
        finally
        {
            witness.ReleaseHandler.TrySetResult();
            witness.Owned?.Release(witness.OwnedFault);
            if (!witness.SuppressOwnedFlow)
                witness.Provider.Release(witness.ProviderFault);
        }

        if (witness.SuppressOwnedFlow)
        {
            Ensure(await invocation.WaitAsync(guard.Token) == 1 && !mapper.Observed.Task.IsCompleted,
                "the fallback publishes the handler result after the original owned disposal");
        }
        else
        {
            try
            {
                _ = await invocation.WaitAsync(guard.Token);
                Ensure(false, "cleanup failure cannot publish the handler result");
            }
            catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.FailedPrecondition)
            {
                var mapped = await mapper.Observed.Task.WaitAsync(guard.Token);
                var sameFailures = witness.OwnedFault is { } ownedFault && witness.ProviderFault is { } providerFault
                    ? mapped.Error is AggregateException { InnerExceptions: [var first, var second] } &&
                        ReferenceEquals(first, ownedFault) && ReferenceEquals(second, providerFault)
                    : ReferenceEquals(mapped.Error, witness.OwnedFault ?? witness.ProviderFault);
                Ensure(sameFailures && ReferenceEquals(mapped.Ambient, original) && mapped.Marker == 0,
                    "mapping keeps owned then provider fault identity and does not see cleanup-only ambient state");
            }
        }
        Ensure(await log.ScopeExited(id).WaitAsync(guard.Token) is { Ambient: null, Marker: 0 },
            "request scope closes outside the call and cleanup contexts");
        await WaitUntilAsync(() => connection.ActiveCalls == 0 && server.ActiveCallCountForDiagnostics == 0 &&
            connection.NStudyBindings.Snapshot().Users == 0 && !connection.CallCancellations.TryGetValue(id, out _));
        var providerUses = witness.SuppressOwnedFlow ? 0 : 1;
        Ensure(witness.ProviderStarts == providerUses && witness.Provider.Registrations == providerUses &&
               witness.Provider.Consumptions == providerUses && witness.ServiceDisposals == 1 &&
               witness.Owned is null or { Registrations: 1, Consumptions: 1 } &&
               await service.ReadFreshAsync().AsTask().WaitAsync(guard.Token) == 2,
            "the provider, binding and permit retire once, and the same session recovers");
        await client.StopAsync();
        await server.StopAsync(TimeSpan.FromSeconds(2));
        await stop.CancelAsync();
        await IgnoreStopAsync(serverTask);
    }

    private sealed class ProviderCleanupWitness(bool suspendHandler, OwnedDisposalMode ownedMode, bool providerFaults)
    {
        internal readonly bool SuspendHandler = suspendHandler;
        internal readonly bool VerifyHandlerAmbient = suspendHandler && ownedMode == OwnedDisposalMode.Faulting && providerFaults;
        internal readonly TaskCompletionSource<SharpLinkCallContextSnapshot?> HandlerEntered =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<(SharpLinkCallContextSnapshot? Ambient, int Marker, int InheritedMarker)> OwnedEntered =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<(SharpLinkCallContextSnapshot? Ambient, int Marker)> ProviderEntered =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource ReleaseHandler = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly GatedCleanupSource? Owned = ownedMode == OwnedDisposalMode.Inline ? null : new();
        internal readonly GatedCleanupSource Provider = new();
        internal readonly InvalidOperationException? OwnedFault = ownedMode == OwnedDisposalMode.Faulting
            ? new("gated owned disposal failed") : null;
        internal readonly InvalidOperationException? ProviderFault = providerFaults ? new("gated provider failed") : null;
        internal readonly bool SuppressOwnedFlow = ownedMode == OwnedDisposalMode.SuppressesFlow;
        internal int ServiceDisposals, ProviderStarts;
    }

    private sealed class GatedCleanupSource : IValueTaskSource
    {
        private ManualResetValueTaskSourceCore<bool> _source = new() { RunContinuationsAsynchronously = true };
        private int _released;
        internal readonly TaskCompletionSource Registered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Registrations, Consumptions;
        internal bool RegistrationFlowSuppressed;
        internal ValueTask Pending => new(this, _source.Version);

        internal void Release(Exception? failure = null)
        {
            if (Interlocked.Exchange(ref _released, 1) != 0)
                return;
            if (failure is null)
                _source.SetResult(true);
            else
                _source.SetException(failure);
        }

        public ValueTaskSourceStatus GetStatus(short token) => _source.GetStatus(token);
        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        {
            Interlocked.Increment(ref Registrations);
            RegistrationFlowSuppressed = ExecutionContext.IsFlowSuppressed();
            _source.OnCompleted(continuation, state, token, flags);
            Registered.TrySetResult();
        }

        public void GetResult(short token)
        {
            Interlocked.Increment(ref Consumptions);
            _source.GetResult(token);
        }
    }

    private sealed class GatedProviderResource(ProviderCleanupWitness witness) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref witness.ProviderStarts);
            witness.ProviderEntered.SetResult((SharpLinkCallContext.Current, SReadyDisposalMarker.Value));
            SReadyDisposalMarker.Value = 2;
            return witness.Provider.Pending;
        }
    }

    private sealed class ProviderCleanupProbe(IServiceProvider scope, ProviderCleanupWitness witness) :
        IReadyProviderScopeProbe, IAsyncDisposable
    {
        private bool _gated;

        public ValueTask<int> RunAsync(SharpLinkCallContextSnapshot? context = null)
        {
            Ensure(context is not null && ReferenceEquals(context, SharpLinkCallContext.Current),
                "generated and ambient contexts must agree");
            _gated = true;
            if (!witness.SuppressOwnedFlow)
                _ = scope.GetRequiredService<GatedProviderResource>();
            if (witness.VerifyHandlerAmbient)
                SReadyDisposalMarker.Value = HandlerAmbientMarker;
            witness.HandlerEntered.SetResult(context);
            return witness.SuspendHandler
                ? WaitForReleaseAsync(witness.ReleaseHandler.Task, witness.VerifyHandlerAmbient ? context : null)
                : ValueTask.FromResult(1);
        }

        private static async ValueTask<int> WaitForReleaseAsync(Task release, SharpLinkCallContextSnapshot? expectedAmbient)
        {
            await release.ConfigureAwait(false);
            if (expectedAmbient is not null)
                Ensure(ReferenceEquals(expectedAmbient, SharpLinkCallContext.Current) &&
                    SReadyDisposalMarker.Value == HandlerAmbientMarker, "the pending handler retains its ambient marker");
            return 1;
        }

        public ValueTask<int> ReadFreshAsync() => SReadyDisposalMarker.Value == 0 && !ExecutionContext.IsFlowSuppressed()
            ? ValueTask.FromResult(2) : throw new InvalidOperationException("Leaked lease context.");

        public ValueTask DisposeAsync()
        {
            if (_gated)
            {
                Interlocked.Increment(ref witness.ServiceDisposals);
                var inheritedMarker = SReadyDisposalMarker.Value;
                SReadyDisposalMarker.Value = 1;
                var disposal = witness.Owned?.Pending ?? default;
                if (witness.SuppressOwnedFlow)
                {
                    Ensure(!disposal.IsCompleted && !ExecutionContext.IsFlowSuppressed(),
                        "the disposer obtains a pending receipt before suppressing its own flow");
                    // The framework receives the original pending receipt while flow is suppressed.
                    _ = ExecutionContext.SuppressFlow();
                }
                witness.OwnedEntered.SetResult((SharpLinkCallContext.Current, SReadyDisposalMarker.Value, inheritedMarker));
                return disposal;
            }
            return default;
        }
    }

    [Test]
    [NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ReadyCallHandlesProviderDisposalReenteringDuringRegistration(bool suspendHandler)
    {
        var owned = new InlineDisposeSource(nextMarker: 2);
        var provider = new InlineDisposeSource(nextMarker: 3);
        var entered = new TaskCompletionSource<SharpLinkCallContextSnapshot?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var log = new LeaseTailScopeLogger();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using var serverCancellation = new CancellationTokenSource();
        var builder = SharpLinkServerBuilder.Create()
            .UseLoggerFactory(log)
            .UseServiceProvider(new InlineScopeProvider(provider))
            .ReplaceService<IReadyProviderScopeProbe>(_ => new InlineCleanupProbe(owned, entered, release, suspendHandler),
                SharpLinkServiceLifetime.Call)
            .UseTcp(0, IPAddress.Loopback);
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = (SharpLinkServer)builder.Build();
        var serverTask = server.RunUntilStoppedAsync(serverCancellation.Token).AsTask();
        await using var client = CreateClient(port);
        await client.ConnectAsync(guard.Token);
        var service = await client.PrepareTestServiceAsync<IReadyProviderScopeProbe>();
        var connection = ServerRegistryTestAccessor.ActiveConnections(server).Values.Single();
        var invocation = service.RunAsync().AsTask();
        SharpLinkCallContextSnapshot? context;
        long requestId;
        try
        {
            context = await entered.Task.WaitAsync(guard.Token);
            requestId = connection.LastAcceptedRequestId;
            if (suspendHandler)
            {
                await WaitUntilAsync(() => connection.CallCancellations.TryGetValue(requestId, out var owner) &&
                    ReadReadyDisposalPhase(owner) == SharpLinkServer.ServiceScopePhase.Handler);
                Ensure(!invocation.IsCompleted && owned.Registrations == 0, "disposal starts after the pending handler");
            }
        }
        finally
        {
            release.TrySetResult(1);
        }
        Ensure(await invocation.WaitAsync(guard.Token) == 1, "the RPC result survives both inline continuations");
        Ensure(await log.ScopeExited(requestId).WaitAsync(guard.Token) is { Ambient: null },
            "the detached consumer releases the log scope outside the call context");
        Ensure(context is not null && owned.Observation == (context, 1, true) && provider.Observation == (context, 2, true) &&
            owned.Registrations == 1 && provider.Registrations == 1 && owned.Consumptions == 1 && provider.Consumptions == 1,
            "both sources are consumed once, on their registration stack, and provider cleanup inherits the service context");
        await WaitUntilAsync(() => connection.ActiveCalls == 0 && connection.NStudyBindings.Snapshot().Users == 0 &&
            !connection.CallCancellations.TryGetValue(requestId, out _));
        Ensure(await service.ReadFreshAsync().AsTask().WaitAsync(guard.Token) == 2,
            "a later call on the same session does not inherit the disposed call's state");
        await client.StopAsync();
        await server.StopAsync(TimeSpan.FromSeconds(2));
        await serverCancellation.CancelAsync();
        await IgnoreStopAsync(serverTask);
    }

    private sealed class InlineCleanupProbe(
        InlineDisposeSource disposal, TaskCompletionSource<SharpLinkCallContextSnapshot?> entered,
        TaskCompletionSource<int> release, bool suspendHandler) : IReadyProviderScopeProbe, IAsyncDisposable
    {
        private bool _gated;

        public ValueTask<int> RunAsync(SharpLinkCallContextSnapshot? context = null)
        {
            Ensure(context is not null && ReferenceEquals(context, SharpLinkCallContext.Current),
                "generated and ambient contexts must agree");
            _gated = true;
            entered.SetResult(context);
            return suspendHandler ? new(release.Task) : ValueTask.FromResult(1);
        }

        public ValueTask<int> ReadFreshAsync()
            => SReadyDisposalMarker.Value == 0
                ? ValueTask.FromResult(2) : throw new InvalidOperationException("Leaked lease context.");

        public ValueTask DisposeAsync()
        {
            if (!_gated)
                return default;
            SReadyDisposalMarker.Value = 1;
            return disposal.Pending;
        }
    }

    // An ordinary DI provider would wrap an async dependency's ValueTask. Instead,
    // expose the raw source as the first scope's own DisposeAsync result.
    private sealed class InlineScopeProvider(InlineDisposeSource disposal) : IServiceProvider, IServiceScopeFactory
    {
        private InlineDisposeSource? _firstDisposal = disposal;

        public object? GetService(Type serviceType) => serviceType == typeof(IServiceScopeFactory) ? this : null;
        public IServiceScope CreateScope() => new Scope(this, Interlocked.Exchange(ref _firstDisposal, null));

        private sealed class Scope(IServiceProvider services, InlineDisposeSource? disposal) : IServiceScope, IAsyncDisposable
        {
            public IServiceProvider ServiceProvider => services;
            public void Dispose() => throw new NotSupportedException();
            public ValueTask DisposeAsync() => disposal?.Pending ?? default;
        }
    }

    private sealed class InlineDisposeSource(int nextMarker) : IValueTaskSource
    {
        private ManualResetValueTaskSourceCore<bool> _source;
        private int _registeringThread;

        internal ValueTask Pending => new(this, _source.Version);
        internal int Registrations { get; private set; }
        internal int Consumptions { get; private set; }
        internal (SharpLinkCallContextSnapshot? Context, int Marker, bool Inline) Observation { get; private set; }

        public ValueTaskSourceStatus GetStatus(short token) => _source.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        {
            Registrations++;
            _source.OnCompleted(continuation, state, token, flags);
            _registeringThread = Environment.CurrentManagedThreadId;
            try { _source.SetResult(true); }
            finally { _registeringThread = 0; }
        }

        public void GetResult(short token)
        {
            _source.GetResult(token);
            Consumptions++;
            Observation = (SharpLinkCallContext.Current, SReadyDisposalMarker.Value,
                _registeringThread == Environment.CurrentManagedThreadId);
            SReadyDisposalMarker.Value = nextMarker;
        }
    }

}

[RpcContract]
public interface IReadyProviderScopeProbe : IService
{
    [NonCancellable]
    ValueTask<int> RunAsync(SharpLinkCallContextSnapshot? context = null);

    [NonCancellable]
    ValueTask<int> ReadFreshAsync();
}

// Provides generated registration; both tests replace it with their own per-call factory.
[RpcService(Lifetime = SharpLinkServiceLifetime.Call)]
public sealed class ReadyProviderScopeProbe : IReadyProviderScopeProbe
{
    public ValueTask<int> RunAsync(SharpLinkCallContextSnapshot? context = null) => ValueTask.FromResult(1);
    public ValueTask<int> ReadFreshAsync() => ValueTask.FromResult(2);
}
