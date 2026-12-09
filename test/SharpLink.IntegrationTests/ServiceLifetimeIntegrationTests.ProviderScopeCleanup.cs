using Microsoft.Extensions.DependencyInjection;
using System.Reflection;
using System.Threading.Tasks.Sources;

namespace SharpLink.IntegrationTests;

public sealed partial class ServiceLifetimeIntegrationTests
{
    private static readonly AsyncLocal<int> SReadyDisposalMarker = new();
    private static readonly FieldInfo SReadyDisposalScope = typeof(ServerCallCancellationState)
        .GetField("_readyServiceScope", BindingFlags.Instance | BindingFlags.NonPublic)!;

    private static SharpLinkServer.ServiceScopePhase? ReadReadyDisposalPhase(ServerCallCancellationState state)
    {
        var scope = (SharpLinkServer.PendingServiceScope)SReadyDisposalScope.GetValue(state)!;
        return scope.Context is null ? null : scope.Phase;
    }

    [Test]
    [NotInParallel]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(true, true)]
    public async Task ReadyCallRetainsCapacityAndBindingUntilProviderFault(bool suspendHandler, bool suspendOwnedDisposal)
    {
        var witness = new ProviderFaultWitness(suspendHandler, suspendOwnedDisposal);
        var mapper = new LeaseTailExceptionMapper(static () => SReadyDisposalMarker.Value);
        using var log = new LeaseTailScopeLogger(static () => SReadyDisposalMarker.Value);
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using var stop = new CancellationTokenSource();
        await using var provider = new ServiceCollection()
            .AddScoped(_ => new FaultingProviderResource(witness)).BuildServiceProvider(validateScopes: true);
        var builder = SharpLinkServerBuilder.Create()
            .UseServiceProvider(provider)
            .UseLoggerFactory(log)
            .UseExceptionMapper(mapper)
            .UseRuntime(options =>
            {
                options.FlowControl.MaxConcurrentCallsPerConnection = 1;
                options.FlowControl.MaxConcurrentCallsPerServer = 1;
            })
            .ReplaceService<IReadyProviderScopeProbe>(scope => new ProviderFaultProbe(scope, witness),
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
        try
        {
            original = await witness.HandlerEntered.Task.WaitAsync(guard.Token);
            id = connection.LastAcceptedRequestId;
            if (suspendHandler)
            {
                await WaitUntilAsync(() => connection.CallCancellations.TryGetValue(id, out var owner) &&
                    ReadReadyDisposalPhase(owner) == SharpLinkServer.ServiceScopePhase.Handler);
                Ensure(!witness.OwnedEntered.Task.IsCompleted && !invocation.IsCompleted,
                    "the owned service cannot dispose before the genuinely pending handler");
            }
            witness.ReleaseHandler.TrySetResult();
            if (witness.Owned is { } owned)
            {
                var ownedEntry = await witness.OwnedEntered.Task.WaitAsync(guard.Token);
                await owned.Registered.Task.WaitAsync(guard.Token);
                await WaitUntilAsync(() => connection.CallCancellations.TryGetValue(id, out var owner) &&
                    ReadReadyDisposalPhase(owner) == SharpLinkServer.ServiceScopePhase.OwnedDisposal);
                Ensure(original is not null && ReferenceEquals(original, ownedEntry.Ambient) && ownedEntry.Marker == 1 &&
                    !witness.ProviderEntered.Task.IsCompleted && owned.Consumptions == 0,
                    "the owned service suspends in the original context before provider cleanup starts");
                EnsureCallIsStillOwned("service");
                owned.Release();
            }
            var providerEntry = await witness.ProviderEntered.Task.WaitAsync(guard.Token);
            await witness.Provider.Registered.Task.WaitAsync(guard.Token);
            await WaitUntilAsync(() => connection.CallCancellations.TryGetValue(id, out var owner) &&
                ReadReadyDisposalPhase(owner) == SharpLinkServer.ServiceScopePhase.ProviderDisposal);
            Ensure(original is not null && ReferenceEquals(original, providerEntry.Ambient) &&
                providerEntry.Marker == 1 && witness.ServiceDisposals == 1 &&
                (witness.Owned is null || witness.Owned.Consumptions == 1),
                "the real Microsoft DI provider sees the owned service's original cleanup context");

            Ensure(witness.Provider.Consumptions == 0, "the provider fault is still gated after registration");
            EnsureCallIsStillOwned("provider");

            try
            {
                _ = await service.ReadFreshAsync().AsTask().WaitAsync(guard.Token);
                Ensure(false, "a sibling may not reuse the permit while provider disposal is pending");
            }
            catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.ResourceExhausted) { }
            Ensure(!invocation.IsCompleted && witness.ProviderStarts == 1,
                "rejecting the sibling cannot complete or repeat the provider disposal");

            void EnsureCallIsStillOwned(string phase) => Ensure(
                !invocation.IsCompleted && !log.ScopeExited(id).IsCompleted && connection.ActiveCalls == 1 &&
                server.ActiveCallCountForDiagnostics == 1 && connection.NStudyBindings.Snapshot().Users == 1,
                $"the suspended {phase} retains the physical call, capacity, binding and log scope");
        }
        finally
        {
            witness.ReleaseHandler.TrySetResult();
            witness.Owned?.Release();
            witness.Provider.Release(witness.ProviderFault);
        }

        try
        {
            _ = await invocation.WaitAsync(guard.Token);
            Ensure(false, "provider fault cannot publish the handler result");
        }
        catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.FailedPrecondition)
        {
            var mapped = await mapper.Observed.Task.WaitAsync(guard.Token);
            Ensure(ReferenceEquals(mapped.Error, witness.ProviderFault) && ReferenceEquals(mapped.Ambient, original) &&
                mapped.Marker == 0, "mapping sees the same single provider fault, not cleanup-only ambient state");
        }
        Ensure(await log.ScopeExited(id).WaitAsync(guard.Token) is { Ambient: null, Marker: 0 },
            "request scope closes outside the call and cleanup contexts");
        await WaitUntilAsync(() => connection.ActiveCalls == 0 && server.ActiveCallCountForDiagnostics == 0 &&
            connection.NStudyBindings.Snapshot().Users == 0 && !connection.CallCancellations.TryGetValue(id, out _));
        Ensure(witness.ProviderStarts == 1 && witness.Provider is { Registrations: 1, Consumptions: 1 } &&
               witness.ServiceDisposals == 1 && witness.Owned is null or { Registrations: 1, Consumptions: 1 } &&
               await service.ReadFreshAsync().AsTask().WaitAsync(guard.Token) == 2,
            "the provider, binding and permit retire once, and the same session recovers");
        await client.StopAsync();
        await server.StopAsync(TimeSpan.FromSeconds(2));
        await stop.CancelAsync();
        await IgnoreStopAsync(serverTask);
    }

    private sealed class ProviderFaultWitness(bool suspendHandler, bool suspendOwnedDisposal)
    {
        internal readonly bool SuspendHandler = suspendHandler;
        internal readonly TaskCompletionSource<SharpLinkCallContextSnapshot?> HandlerEntered =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<(SharpLinkCallContextSnapshot? Ambient, int Marker)> OwnedEntered =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<(SharpLinkCallContextSnapshot? Ambient, int Marker)> ProviderEntered =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource ReleaseHandler = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly GatedCleanupSource? Owned = suspendOwnedDisposal ? new() : null;
        internal readonly GatedCleanupSource Provider = new();
        internal readonly InvalidOperationException ProviderFault = new("gated provider failed");
        internal int ServiceDisposals, ProviderStarts;
    }

    private sealed class GatedCleanupSource : IValueTaskSource
    {
        private ManualResetValueTaskSourceCore<bool> _source = new() { RunContinuationsAsynchronously = true };
        private int _released;
        internal readonly TaskCompletionSource Registered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Registrations, Consumptions;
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
            _source.OnCompleted(continuation, state, token, flags);
            Registered.TrySetResult();
        }

        public void GetResult(short token)
        {
            Interlocked.Increment(ref Consumptions);
            _source.GetResult(token);
        }
    }

    private sealed class FaultingProviderResource(ProviderFaultWitness witness) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref witness.ProviderStarts);
            witness.ProviderEntered.SetResult((SharpLinkCallContext.Current, SReadyDisposalMarker.Value));
            SReadyDisposalMarker.Value = 2;
            return witness.Provider.Pending;
        }
    }

    private sealed class ProviderFaultProbe(IServiceProvider scope, ProviderFaultWitness witness) :
        IReadyProviderScopeProbe, IAsyncDisposable
    {
        private bool _gated;

        public ValueTask<int> RunAsync(SharpLinkCallContextSnapshot? context = null)
        {
            Ensure(context is not null && ReferenceEquals(context, SharpLinkCallContext.Current),
                "generated and ambient contexts must agree");
            _gated = true;
            _ = scope.GetRequiredService<FaultingProviderResource>();
            witness.HandlerEntered.SetResult(context);
            return witness.SuspendHandler ? WaitForReleaseAsync(witness.ReleaseHandler.Task) : ValueTask.FromResult(1);
        }

        private static async ValueTask<int> WaitForReleaseAsync(Task release)
        {
            await release.ConfigureAwait(false);
            return 1;
        }

        public ValueTask<int> ReadFreshAsync() => SReadyDisposalMarker.Value == 0
            ? ValueTask.FromResult(2) : throw new InvalidOperationException("Leaked lease marker.");

        public ValueTask DisposeAsync()
        {
            if (_gated)
            {
                Interlocked.Increment(ref witness.ServiceDisposals);
                SReadyDisposalMarker.Value = 1;
                witness.OwnedEntered.SetResult((SharpLinkCallContext.Current, SReadyDisposalMarker.Value));
                return witness.Owned?.Pending ?? default;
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
