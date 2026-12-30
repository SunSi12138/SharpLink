namespace SharpLink.Client;

internal sealed partial class SharpLinkClient :
    ISharpLinkClient,
    ISharpLinkClientTopologyReadiness,
    ISharpLinkPreparedProxyFactory,
    ISharpLinkLocalContractBinding,
    ISharpLinkRemoteContractReadiness,
    ISharpLinkRemoteContractReplacementReadiness,
    IDynamicAssemblyRegistrationInspector,
    ISharpLinkClientDrainInspector,
    ISharpLinkClientTimeProvider
{
    private readonly IClientTransportFactory transportFactory;
    private readonly IEndpointClusterRuntime? _cluster;
    // Retained for endpoint-aware diagnostics without routing fixed calls through cluster selection.
    private readonly SharpLinkEndpoint? _fixedEndpoint;
    private readonly SharpLinkRuntimeContext _runtimeContext;
    private readonly EndpointVersionServices _versions;
    private readonly ClientAssemblyRegistry _assemblyRegistry;
    // The registry owns and atomically publishes the snapshots behind this shared lookup.
    private ClientProxyLookup _proxies;
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly Lock _stateGate = new();
    private readonly Lock _readySignalGate = new();
    private readonly Lock _poolGate = new();
    private readonly FrameworkTaskSupervisor _frameworkTasks;
    private SemaphoreSlim? _reconnectSignal;
    private ClientConnection[] _readyConnections = [];
    private readonly HashSet<ClientConnection> _connections = [];
    private bool _poolStopping;
    private Task? _connectTask;
    private Task? _reconnectTask;
    private Task? _expansionTask;
    private Task? _stopTask;
    private int _stopStarted;
    private TaskCompletionSource<bool> _readySignal = CreateReadySignal();
    private int _activeLogicalInvocations;
    private int _state = (int)ClientDialPhase.Created;
    private long _reconnectDelayTicks;
    private long _readyTimestamp;
    private bool _hasReconnectReadyTimestamp;
    private readonly TimeSpan _heartbeatInterval;
    private readonly TimeSpan _heartbeatTimeout;
    private readonly bool _hasRequestTimeout;
    private readonly TimeSpan _requestTimeoutValue;
    private readonly ClientRequestTimeoutSource _requestTimeoutSource;
    private readonly ISharpLinkClientAuthenticator? _authenticator;
    private readonly SharpLinkProtocolOptions _protocolOptions;
    private readonly ILogger _logger;
    private readonly RpcSessionFlushOptions? _rpcSessionFlushOptions;
    private readonly SharpLinkConnectionPoolOptions _connectionPoolOptions;
    private readonly SharpLinkRetryOptions? _retryOptions;
    private readonly ISharpLinkRetryPolicy? _retryPolicy;
    private volatile ISharpLinkEndpointAdmissionPolicy? _endpointAdmissionPolicy;
    private readonly ISharpLinkReconnectJitter _reconnectJitter;
    private readonly Func<CancellationToken, ValueTask>? _beforeReadyPublicationTestHook;

    /// <summary>
    /// Initializes a Client from the explicit composition materialized by <see cref="SharpLinkClientBuilder"/>.
    /// It intentionally performs no catalog discovery, option clone/default, topology selection, endpoint
    /// factory call, or RuntimeContext materialization. The already-tagged topology is bound here so the
    /// Client is fully valid when construction completes.
    /// </summary>
    internal SharpLinkClient(ClientRuntimeComposition composition)
    {
        ArgumentNullException.ThrowIfNull(composition);
        _maximumReadinessWaitThreshold = composition.Readiness.MaximumWaitThreshold;
        _readinessFacts = new ClientReadinessFacts(
            composition.Readiness.InitialActiveEndpoints,
            ReadyEndpoints: 0,
            ReadyConnections: 0,
            composition.Readiness.InitialTargetReadyEndpoints);
        _readinessPublication = new ClientReadinessPublication(DialPhase, _readinessFacts);
        transportFactory = composition.TransportFactory;
        _runtimeContext = composition.RuntimeContext;
        _versions = _runtimeContext.CreateEndpointVersions();
        _requestCompressionPolicy = CompressionSendPolicyState.CreateInitial(composition.RequestCompressionPolicy);
        _beforeReadyPublicationTestHook = composition.BeforeReadyPublicationTestHook;
        _proxies = new ClientProxyLookup(composition.StaticProxies, PulseRemoteContractWaiters);
        _implicitHandshakeBindings = !composition.ImplicitContractBindingDisabled && composition.DeclaredContracts.Length == 0;
        _handshakeBindings = BuildHandshakeBindings(composition);
        _heartbeatInterval = composition.HeartbeatInterval;
        _heartbeatTimeout = composition.HeartbeatTimeout;
        _hasRequestTimeout = composition.HasRequestTimeout;
        _requestTimeoutValue = composition.RequestTimeout;
        _requestTimeoutSource = composition.RequestTimeoutSource;
        _authenticator = composition.Authenticator;
        _protocolOptions = composition.ProtocolOptions;
        _rpcSessionFlushOptions = composition.RpcSessionFlushOptions;
        _connectionPoolOptions = composition.ConnectionPoolOptions;
        TypedInterceptors = new(composition.UnaryInterceptors, owner: this, detachedResults: true);
        _retryOptions = composition.RetryOptions;
        _retryPolicy = composition.RetryPolicy;
        _endpointAdmissionPolicy = composition.EndpointAdmissionPolicy;
        _reconnectPolicyConfiguration = new ReconnectPolicyGeneration(0, composition.ReconnectPolicy);
        _reconnectDelayTicks = composition.ReconnectPolicy.InitialDelay.Ticks;
        _reconnectJitter = composition.ReconnectJitter;
        _logger = composition.Logger;
        _frameworkTasks = composition.FrameworkTasks;
        _assemblyRegistry = new ClientAssemblyRegistry(
            _runtimeContext,
            composition.StaticManifests,
            _proxies,
            () => DialPhase,
            TrackFrameworkTask);

        // Builder has already selected and materialized exactly one tagged topology. Creating the
        // Client-owned cluster object here does not enumerate endpoints, invoke a transport factory,
        // or reinterpret mutable Builder state.
        switch (composition.Topology)
        {
            case FixedClientRuntimeTopologyComposition fixedTopology:
                _fixedEndpoint = fixedTopology.Endpoint;
                _cluster = null;
                break;
            case StaticClientRuntimeTopologyComposition staticTopology:
                _fixedEndpoint = null;
                _cluster = new StaticClusterRuntime(this, staticTopology);
                break;
            case DynamicClientRuntimeTopologyComposition dynamicTopology:
                _fixedEndpoint = null;
                _cluster = new DynamicClusterRuntime(this, dynamicTopology);
                break;
            default:
                throw new UnreachableException();
        }
    }

    internal static FrameworkTaskSupervisor CreateFrameworkTaskSupervisor(ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(logger);
        return new FrameworkTaskSupervisor((operation, exception) =>
            LogClientBackgroundLoopUnhandledException(logger, operation, exception));
    }

    public IRpcRuntimeContext RuntimeContext => _runtimeContext;

    TimeProvider ISharpLinkClientTimeProvider.TimeProvider
        => _runtimeContext.TimeProvider;

    // Physical dial ownership is not the public runtime lifecycle or RPC readiness.
    private ClientDialPhase DialPhase
        => (ClientDialPhase)Volatile.Read(ref _state);

    public ValueTask DisposeAsync() => StopAsync();

    public ValueTask StopAsync(CancellationToken cancellationToken = default)
        => StopWithGraceAsync(TimeSpan.Zero, cancellationToken);

    internal ValueTask StopWithGraceAsync(TimeSpan gracefulTimeout, CancellationToken cancellationToken)
    {
        Task stopTask;
        lock (_stateGate)
        {
            if (_stopTask is null)
            {
                Volatile.Write(ref _stopStarted, 1);
                // DisposeAsync on a transport may synchronously call StopAsync again.
                // Publish the one joinable task before any cleanup callback runs.
                var owner = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
                _stopTask = owner.Task.Unwrap();
                owner.SetResult(StopCoreAsync(gracefulTimeout));
            }
            stopTask = _stopTask;
        }

        return cancellationToken.CanBeCanceled
            ? new ValueTask(stopTask.WaitAsync(cancellationToken))
            : new ValueTask(stopTask);
    }

    private async Task StopCoreAsync(TimeSpan gracefulTimeout)
    {
        _versions.SealVersionObservations();
        var cleanupFailures = new List<Exception>();
        lock (_stateGate)
            TransitionTo(ClientDialPhase.Draining);
        _assemblyRegistry.BeginShutdown();
        _cluster?.BeginStop();
        lock (_poolGate)
        {
            _poolStopping = true;
            if (gracefulTimeout == TimeSpan.Zero)
                _frameworkTasks.Seal();
        }

        // The topology now retains ownership even when the last call on a draining
        // connection completes. Keep readers and stream cleanup alive until the fence.
        if (gracefulTimeout > TimeSpan.Zero)
        {
            try { await DrainBeforeStopAsync(gracefulTimeout).ConfigureAwait(false); }
            catch (Exception exception) { cleanupFailures.Add(exception); }
            lock (_poolGate)
                _frameworkTasks.Seal();
        }
        try { await _shutdownCts.CancelAsync().ConfigureAwait(false); }
        catch (Exception exception) { cleanupFailures.Add(exception); }
        PulseReadySignal();

        if (_cluster is null)
            await StopFixedPoolAsync(cleanupFailures).ConfigureAwait(false);
        else
        {
            try { await _cluster.StopAsync().ConfigureAwait(false); }
            catch (Exception exception) { cleanupFailures.Add(exception); }
        }

        cleanupFailures.AddRange(await _assemblyRegistry.DrainForShutdownAsync().ConfigureAwait(false));

        try { await _frameworkTasks.DrainAsync().ConfigureAwait(false); }
        catch (Exception exception) { cleanupFailures.Add(exception); }

        try
        {
            var release = _cluster is null ? transportFactory.DisposeAsync() : _cluster.DisposeResourcesAsync();
            await release.ConfigureAwait(false);
        }
        catch (Exception exception) { cleanupFailures.Add(exception); }
        try { _reconnectSignal?.Dispose(); }
        catch (Exception exception) { cleanupFailures.Add(exception); }
        try { _shutdownCts.Dispose(); }
        catch (Exception exception) { cleanupFailures.Add(exception); }
        try { _runtimeContext.ReleaseEndpoint(); }
        catch (Exception exception) { cleanupFailures.Add(exception); }
        TransitionTo(ClientDialPhase.Stopped);
        ThrowStopCleanupFailures(cleanupFailures);
    }

    private async ValueTask StopFixedPoolAsync(List<Exception> cleanupFailures)
    {
        var stoppingException = CreateConnectionClosedException("Client is stopping.");
        ClientConnection[] connections;
        lock (_poolGate)
        {
            connections = [.. _connections];
            _connections.Clear();
            PublishReadySnapshotLocked();
        }
        for (var index = 0; index < connections.Length; index++)
        {
            try { connections[index].Fail(stoppingException); }
            catch (Exception exception) { cleanupFailures.Add(exception); }
            try { await connections[index].DisposeAsync().ConfigureAwait(false); }
            catch (Exception exception) { cleanupFailures.Add(exception); }
        }
    }

    private static void ThrowStopCleanupFailures(List<Exception> failures)
    {
        if (failures.Count == 0)
            return;
        if (failures.Count == 1)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failures[0]).Throw();
        throw new AggregateException(failures);
    }

    private static bool IsExpectedStopException(Exception exception)
        => exception is OperationCanceledException or ObjectDisposedException or IOException or SocketException or
            SharpLinkException { Code: SharpLinkErrorCode.ConnectionClosed or SharpLinkErrorCode.Unavailable };

    internal void TrackFrameworkTask(
        Task task,
        string operation,
        TaskObservationMode observationMode = TaskObservationMode.FrameworkOwned)
        => _frameworkTasks.Track(task, operation, observationMode, IsExpectedStopException);

    internal void BeginFrameworkOperation(
        object key,
        string operation,
        TaskObservationMode observationMode = TaskObservationMode.FrameworkOwned)
        => _frameworkTasks.BeginTrackedOperation(key, operation, observationMode, IsExpectedStopException);

    internal void CompleteFrameworkOperation(object key, Exception? fault = null)
        => _frameworkTasks.CompleteTrackedOperation(key, fault);

    internal FrameworkTaskSupervisorSnapshot FrameworkTaskSnapshotForDiagnostics
        => _frameworkTasks.CaptureSnapshot();



    private static SharpLinkException CreateConnectionClosedException(string message, Exception? innerException = null)
        => new(SharpLinkErrorCode.ConnectionClosed, message, innerException);

    private static SharpLinkException CreateHeartbeatTimeoutException(string message)
        => new(SharpLinkErrorCode.HeartbeatTimeout, message);

    private static SharpLinkException CreateProtocolViolationException(string message)
        => new(SharpLinkErrorCode.ProtocolViolation, message);

    internal void TransitionTo(ClientDialPhase state)
    {
        TaskCompletionSource? changed;
        lock (_readinessGate)
        {
            var currentState = (ClientDialPhase)Volatile.Read(ref _state);
            if (currentState == ClientDialPhase.Stopped)
                return;

            var stopStarted = Volatile.Read(ref _stopStarted) != 0;
            if (stopStarted &&
                state is not ClientDialPhase.Draining and not ClientDialPhase.Stopped)
            {
                return;
            }

            state = NormalizeAvailabilityState(
                state,
                currentState,
                _readinessFacts.ReadyConnections,
                stopStarted);
            Interlocked.Exchange(ref _state, (int)state);
            changed = PublishReadinessLocked();
            UpdateReadySignalLevelLocked();
        }
        changed?.TrySetResult();
        if (changed is not null) PulseSchemaCatalog();
        PulseRemoteContractWaiters();
    }

    private static ClientDialPhase NormalizeAvailabilityState(
        ClientDialPhase requestedState,
        ClientDialPhase currentState,
        int readyConnections,
        bool stopStarted)
    {
        // Connection and topology writers publish their immutable facts before lifecycle work
        // continues outside the pool/cluster gate. A later writer can therefore overtake a stale
        // availability-derived state request. Resolve those requests against
        // the latest serialized facts so an older continuation cannot leave the public state and
        // the routable connection snapshot in conflict.
        if (readyConnections == 0 && requestedState == ClientDialPhase.Ready)
        {
            return currentState == ClientDialPhase.Ready
                ? ClientDialPhase.Reconnecting
                : currentState;
        }
        if (readyConnections != 0 && !stopStarted &&
            (requestedState is ClientDialPhase.Connecting or
                ClientDialPhase.Reconnecting or
                ClientDialPhase.Faulted or
                ClientDialPhase.Draining))
        {
            return ClientDialPhase.Ready;
        }
        return requestedState;
    }

    private static TaskCompletionSource<bool> CreateReadySignal()
        => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private void PulseReadySignal()
    {
        lock (_readySignalGate)
            _readySignal.TrySetResult(true);
    }

    internal int ReadyConnectionCount => _cluster?.ReadyConnectionCount ?? Volatile.Read(ref _readyConnections).Length;

    internal int PendingCallCount
    {
        get
        {
            if (_cluster is not null)
                return _cluster.PendingCallCount;
            var connections = Volatile.Read(ref _readyConnections);
            var count = 0;
            for (var index = 0; index < connections.Length; index++)
                count += connections[index].PendingCalls.Count;
            return count;
        }
    }

    internal int ActiveClientCallCount
    {
        get
        {
            if (_cluster is not null)
                return _cluster.ActiveCallCount;
            var connections = Volatile.Read(ref _readyConnections);
            var count = 0;
            for (var index = 0; index < connections.Length; index++)
                count += connections[index].ActiveCallCount;
            return count;
        }
    }

    internal int ActiveClientStreamCount
    {
        get
        {
            if (_cluster is not null)
                return _cluster.ActiveStreamCount;
            var connections = Volatile.Read(ref _readyConnections);
            var count = 0;
            for (var index = 0; index < connections.Length; index++)
                count += connections[index].Session.StreamManager.ActiveStreamCount;
            return count;
        }
    }

    int ISharpLinkClientDrainInspector.ActiveCallCount => Volatile.Read(ref _activeLogicalInvocations);

    int ISharpLinkClientDrainInspector.ActiveStreamCount => ActiveClientStreamCount;

}
