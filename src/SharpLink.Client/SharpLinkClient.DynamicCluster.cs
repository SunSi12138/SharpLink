namespace SharpLink.Client;

internal sealed partial class SharpLinkClient
{
    /// <summary>
    /// Orchestrates resolver topology, connection ownership and focused reconnect/lifecycle collaborators
    /// for a dynamic endpoint cluster.
    /// </summary>
    private sealed partial class DynamicClusterRuntime : EndpointTopologyEngine<DynamicEndpointState>, IEndpointClusterRuntime
    {
        private readonly ISharpLinkEndpointResolver _resolver;
        private readonly SharpLinkEndpointTransportFactory _transportFactory;
        private readonly DynamicClusterTopologyState _current;
        private readonly DynamicClusterConnectionState _connections = new();
        private readonly DynamicClusterRuntimeLifecycle _lifecycle;
        private readonly DynamicClusterReconnectCoordinator _reconnect;
        private TaskCompletionSource _topologyChanged = CreateTopologyChangedSignal();
        private int _initialConnectCoordinatorCount;
        private int _telemetryActiveEndpointCount;
        private int _telemetryReadyEndpointCount;
        private int _telemetryDrainingEndpointCount;

        public DynamicClusterRuntime(
            SharpLinkClient client,
            DynamicClientRuntimeTopologyComposition topology)
            : base(client, topology?.ClusterOptions ?? throw new ArgumentNullException(nameof(topology)))
        {
            _resolver = topology.Resolver;
            _transportFactory = topology.TransportFactory;
            _current = new DynamicClusterTopologyState(
                topology.LoadBalancingStrategy,
                topology.EndpointSelector, _client._logger);
            _lifecycle = new DynamicClusterRuntimeLifecycle(
                _client,
                _resolver,
                _gate,
                snapshot => ApplySnapshotAsync(snapshot),
                UpdateClientReadiness);
            _reconnect = new DynamicClusterReconnectCoordinator(
                _client,
                _gate,
                _options,
                _current,
                _connections,
                () => _lifecycle.IsStopping,
                ConnectOneAsync,
                (task, name) => _lifecycle.TrackTask(task, name));
        }

        public ClientConnection[] CaptureReadyConnections()
        {
            lock (_gate)
                return _connections.CaptureReadyConnections();
        }

        public ClientConnection[] CaptureOwnedConnections()
        {
            lock (_gate)
                return _connections.CaptureOwnedConnections();
        }

        public void BeginStop() => _lifecycle.BeginStop();

        public ValueTask ConnectAsync(CancellationToken cancellationToken, out CredentialAttempt? credential)
            => _lifecycle.ConnectAsync(
                cancellationToken,
                () => ReadyConnectionCount,
                () => _current.Current.Length != 0,
                StartAsync,
                WaitForRecoveryAsync, out credential);

        public override void MarkConnectionDraining(ClientConnection connection)
        {
            ArgumentNullException.ThrowIfNull(connection);
            DynamicEndpointState? endpoint;
            var disposeNow = false;
            lock (_gate)
            {
                if (_lifecycle.IsStopping)
                    return;
                if (!_connections.TryMarkDraining(connection, out endpoint, out disposeNow))
                    return;
                PublishReadySnapshotLocked();
                if (disposeNow)
                {
                    _client.QueueConnectionCleanup(connection, "DynamicClusterForcedRetirementCleanup");
                }
            }
            if (endpoint!.Retiring)
                ScheduleRetiredStateRelease(endpoint);
            else
                _reconnect.EnsureReconnect(endpoint);
            _reconnect.EnsureMinimumReadyEndpoints();
            UpdateClientReadiness();
        }

        public void RetireDrainingConnectionIfIdle(ClientConnection connection)
        {
            if (connection.State != ClientConnectionState.Draining || connection.ActiveCallCount != 0)
                return;
            DynamicEndpointState? endpoint;
            lock (_gate)
            {
                if (_lifecycle.IsStopping)
                    return;
                if (!_connections.TryRetireDrainingIfIdle(connection, out endpoint))
                    return;
                PublishReadySnapshotLocked();
                _client.QueueConnectionCleanup(connection, "DynamicClusterIdleConnectionCleanup");
            }
            if (endpoint!.Retiring)
                ScheduleRetiredStateRelease(endpoint);
            else
                _reconnect.EnsureReconnect(endpoint);
            _reconnect.EnsureMinimumReadyEndpoints();
            UpdateClientReadiness();
        }

        public ValueTask StopAsync() => _lifecycle.StopAsync(DetachForStopLocked);

        private async Task StartAsync(CancellationToken cancellationToken, CredentialAttempt? credential)
        {
            var resolverSucceeded = false;
            try
            {
                var snapshot = await _resolver.ResolveAsync(cancellationToken).ConfigureAwait(false);
                resolverSucceeded = true;
                if (!await ApplySnapshotAsync(snapshot, deferInitialReconciliation: true).ConfigureAwait(false))
                {
                    throw new InvalidOperationException(
                        "The endpoint resolver returned an invalid initial topology.");
                }
                _lifecycle.StartResolverWorker(resolveBeforeWatch: false);
                await ConnectCurrentEndpointsAsync(cancellationToken, credential).ConfigureAwait(false);
                UpdateClientReadiness();
            }
            catch (OperationCanceledException) when (
                cancellationToken.IsCancellationRequested ||
                _client._shutdownCts.IsCancellationRequested ||
                Volatile.Read(ref _client._stopStarted) != 0)
            {
                throw;
            }
            catch (Exception exception)
            {
                if (!resolverSucceeded)
                {
                    _client.RecordClusterConnectionFailure(
                        SharpLinkConnectionFailureStage.Resolve,
                        exception,
                        endpointKey: null);
                    SharpLinkTelemetry.RecordClientResolverFailure();
                }
                _client.TransitionTo(ClientDialPhase.Reconnecting);
                _lifecycle.StartResolverWorker(resolveBeforeWatch: true);
                throw new SharpLinkException(
                    SharpLinkErrorCode.Unavailable,
                    "The endpoint resolver could not provide an initial topology.",
                    exception);
            }
        }

        private async Task WaitForRecoveryAsync()
        {
            while (true)
            {
                if (_lifecycle.IsStopping || _client._shutdownCts.IsCancellationRequested)
                    throw new OperationCanceledException(_client._shutdownCts.Token);
                if (Volatile.Read(ref _client._stopStarted) != 0)
                    throw new OperationCanceledException(_client._shutdownCts.Token);
                if (ReadyConnectionCount != 0 || HasAcceptedEmptyTopology())
                    return;

                _reconnect.EnsureMinimumReadyEndpoints();
                var topologyChanged = CaptureTopologyChangedSignal(out var acceptedEmptyTopology);
                if (acceptedEmptyTopology)
                    return;
                var signal = Volatile.Read(ref _client._readySignal).Task;
                if (ReadyConnectionCount != 0)
                    return;
                await Task.WhenAny(signal, topologyChanged).ConfigureAwait(false);
            }
        }

        private bool HasAcceptedEmptyTopology()
        {
            lock (_gate)
                return _current.HasAcceptedEmptyTopology;
        }

        private Task CaptureTopologyChangedSignal(out bool acceptedEmptyTopology)
        {
            lock (_gate)
            {
                acceptedEmptyTopology = _current.HasAcceptedEmptyTopology;
                return _topologyChanged.Task;
            }
        }

        private static TaskCompletionSource CreateTopologyChangedSignal()
            => new(TaskCreationOptions.RunContinuationsAsynchronously);

        private async Task<bool> ApplySnapshotAsync(
            SharpLinkEndpointSnapshot snapshot,
            bool deferInitialReconciliation = false)
        {
            ArgumentNullException.ThrowIfNull(snapshot);
            SharpLinkEndpoint[] endpoints;
            try
            {
                endpoints = SharpLinkClientBuilder.CreateEndpointSnapshot(snapshot.Endpoints, allowEmpty: true);
                if (endpoints.Length > _options.MaxEndpoints)
                    throw new ArgumentException("The endpoint resolver snapshot exceeds MaxEndpoints.", nameof(snapshot));
            }
            catch (Exception exception)
            {
                _client.RecordClusterConnectionFailure(
                    SharpLinkConnectionFailureStage.Resolve,
                    exception,
                    endpointKey: null);
                SharpLinkTelemetry.RecordClientResolverFailure();
                LogClientResolverUpdateFailed(_client._logger, nameof(ApplySnapshotAsync), exception);
                return false;
            }

            Dictionary<string, DynamicEndpointState> previous;
            HashSet<IClientTransportFactory> ownedFactories;
            lock (_gate)
            {
                if (_lifecycle.IsStopping || snapshot.Version <= _current.LastAcceptedVersion)
                    return false;
                previous = _current.SnapshotCurrentById();
                ownedFactories = GetOwnedFactoriesLocked();
            }

            var created = new Dictionary<string, DynamicEndpointState>(StringComparer.Ordinal);
            try
            {
                for (var index = 0; index < endpoints.Length; index++)
                {
                    var endpoint = endpoints[index];
                    if (previous.TryGetValue(endpoint.Id, out var existing) && SameGeneration(existing.Configuration.Endpoint, endpoint))
                        continue;
                    var factory = SharpLinkClientBuilder.CreateRuntimeTransportFactory(endpoint, _transportFactory, _client._runtimeContext);
                    created.Add(
                        endpoint.Id,
                        _current.CreateState(new StaticEndpointConfiguration(endpoint, factory)));
                    if (factory is AnonymousPipeClientTransportFactory)
                    {
                        throw new InvalidOperationException(
                            "Anonymous-pipe handle offers cannot be used by endpoint clusters.");
                    }
                }
            }
            catch (Exception exception)
            {
                lock (_gate)
                    ownedFactories.UnionWith(GetOwnedFactoriesLocked());
                await _lifecycle.DisposeCreatedFactoriesAsync(created.Values, ownedFactories).ConfigureAwait(false);
                _client.RecordClusterConnectionFailure(
                    SharpLinkConnectionFailureStage.Resolve,
                    exception,
                    endpointKey: null);
                SharpLinkTelemetry.RecordClientResolverFailure();
                LogClientResolverUpdateFailed(_client._logger, nameof(ApplySnapshotAsync), exception);
                return false;
            }

            var abandoned = false;
            var rejectedForFactoryOwnership = false;
            var connectionsToDispose = new List<ClientConnection>();
            var statesToRelease = new List<DynamicEndpointState>();
            TaskCompletionSource? topologyChanged = null;
            DynamicEndpointState[] current;
            lock (_gate)
            {
                if (_lifecycle.IsStopping || snapshot.Version <= _current.LastAcceptedVersion)
                {
                    abandoned = true;
                    ownedFactories.UnionWith(GetOwnedFactoriesLocked());
                    current = [];
                }
                else if (!HasUniqueFactoryOwnershipLocked(created.Values))
                {
                    rejectedForFactoryOwnership = true;
                    ownedFactories.UnionWith(GetOwnedFactoriesLocked());
                    current = [];
                }
                else
                {
                    var nextById = new Dictionary<string, DynamicEndpointState>(endpoints.Length, StringComparer.Ordinal);
                    current = new DynamicEndpointState[endpoints.Length];
                    for (var index = 0; index < endpoints.Length; index++)
                    {
                        var endpoint = endpoints[index];
                        DynamicEndpointState state;
                        if (previous.TryGetValue(endpoint.Id, out var existing) && SameGeneration(existing.Configuration.Endpoint, endpoint))
                        {
                            existing.Configuration.ReplaceEndpoint(endpoint);
                            state = existing;
                        }
                        else
                        {
                            state = created[endpoint.Id];
                            _current.AddState(state);
                        }
                        nextById.Add(endpoint.Id, state);
                        current[index] = state;
                    }

                    foreach (var old in _current.Current)
                    {
                        if (!nextById.TryGetValue(old.Configuration.Endpoint.Id, out var replacement) ||
                            !ReferenceEquals(replacement, old))
                        {
                            RetireEndpointLocked(old, connectionsToDispose, statesToRelease);
                        }
                    }

                    _current.CommitCurrent(nextById, current, snapshot.Version);
                    topologyChanged = _topologyChanged;
                    _topologyChanged = CreateTopologyChangedSignal();
                    SharpLinkTelemetry.AddClientActiveEndpoints(current.Length - _telemetryActiveEndpointCount);
                    _telemetryActiveEndpointCount = current.Length;
                    PublishReadySnapshotLocked(force: true);
                    for (var index = 0; index < connectionsToDispose.Count; index++)
                    {
                        var retired = connectionsToDispose[index];
                        if (retired.Session.PeerTransport is not null)
                            _client.QueueConnectionCleanup(retired, "DynamicClusterTopologyRetirementCleanup");
                        else
                            _lifecycle.TrackTask(DynamicClusterRuntimeLifecycle.DisposeConnectionAsync(retired),
                                "DynamicClusterTopologyRetirementCleanup");
                    }
                    for (var index = 0; index < statesToRelease.Count; index++)
                        ScheduleRetiredStateReleaseLocked(statesToRelease[index]);
                }
            }

            topologyChanged?.TrySetResult();

            if (abandoned || rejectedForFactoryOwnership)
            {
                await _lifecycle.DisposeCreatedFactoriesAsync(created.Values, ownedFactories).ConfigureAwait(false);
                if (rejectedForFactoryOwnership)
                {
                    var exception = new InvalidOperationException(
                        "A resolver snapshot reused a transport factory owned by another endpoint generation.");
                    _client.RecordClusterConnectionFailure(
                        SharpLinkConnectionFailureStage.Resolve,
                        exception,
                        endpointKey: null);
                    SharpLinkTelemetry.RecordClientResolverFailure();
                    LogClientResolverUpdateFailed(
                        _client._logger,
                        nameof(ApplySnapshotAsync),
                        exception);
                }
                return false;
            }

            if (!deferInitialReconciliation)
                _reconnect.EnsureMinimumReadyEndpoints();
            SharpLinkTelemetry.RecordClientResolverUpdate();
            return true;
        }

        private void RetireEndpointLocked(
            DynamicEndpointState endpoint,
            List<ClientConnection> connectionsToDispose,
            List<DynamicEndpointState> statesToRelease)
        {
            if (!_connections.BeginEndpointRetirement(endpoint, connectionsToDispose))
                return;
            SharpLinkTelemetry.AddClientDrainingEndpoints(1);
            _telemetryDrainingEndpointCount++;
            if (_connections.CanRelease(endpoint))
                statesToRelease.Add(endpoint);
        }

        private async Task ConnectCurrentEndpointsAsync(CancellationToken cancellationToken, CredentialAttempt? credential)
        {
            DynamicEndpointState[] endpoints;
            lock (_gate)
                endpoints = [.. _current.Current];
            if (endpoints.Length == 0)
                return;

            Interlocked.Increment(ref _initialConnectCoordinatorCount);
            try
            {
                InitialDialResult selected = default;
                var parallelism = Math.Min(Math.Min(_options.MinReadyEndpoints, endpoints.Length), 4);
                var nextEndpoint = 0;
                var remaining = new List<Task<InitialDialResult>>(parallelism);
                while (nextEndpoint < parallelism)
                {
                    var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    var endpoint = endpoints[nextEndpoint++];
                    var attempt = TryConnectOneAfterInitialReservationAsync(endpoint, cancellationToken, startGate.Task);
                    TrackInitialDials([endpoint], [attempt]);
                    remaining.Add(attempt);
                    startGate.TrySetResult();
                }

                while (remaining.Count != 0)
                {
                    if (cancellationToken.IsCancellationRequested || _client._shutdownCts.IsCancellationRequested)
                    {
                        throw new OperationCanceledException(
                            cancellationToken.IsCancellationRequested ? cancellationToken : _client._shutdownCts.Token);
                    }
                    if (Volatile.Read(ref _client._stopStarted) != 0)
                        throw new OperationCanceledException(_client._shutdownCts.Token);
                    if (ReadyConnectionCount != 0 || HasAcceptedEmptyTopology())
                    {
                        _reconnect.EnsureMinimumReadyEndpoints();
                        return;
                    }

                    var topologyChanged = CaptureTopologyChangedSignal(out var acceptedEmptyTopology);
                    if (acceptedEmptyTopology)
                    {
                        _reconnect.EnsureMinimumReadyEndpoints();
                        return;
                    }
                    var readySignal = Volatile.Read(ref _client._readySignal).Task;
                    var nextDial = Task.WhenAny(remaining);
                    var completed = await Task.WhenAny(nextDial, readySignal, topologyChanged).ConfigureAwait(false);
                    if (!ReferenceEquals(completed, nextDial))
                        continue;

                    var dial = await nextDial.ConfigureAwait(false);
                    remaining.Remove(dial);
                    if (selected.Failure is null) selected = await dial.ConfigureAwait(false);
                    if (ReadyConnectionCount != 0 || HasAcceptedEmptyTopology())
                    {
                        _reconnect.EnsureMinimumReadyEndpoints();
                        return;
                    }

                    if (nextEndpoint >= endpoints.Length)
                        continue;

                    var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    var endpoint = endpoints[nextEndpoint++];
                    var attempt = TryConnectOneAfterInitialReservationAsync(endpoint, cancellationToken, startGate.Task);
                    TrackInitialDials([endpoint], [attempt]);
                    remaining.Add(attempt);
                    startGate.TrySetResult();
                }

                _reconnect.EnsureMinimumReadyEndpoints();
                credential?.Select(selected.Origin);
                throw new SharpLinkException(
                    SharpLinkErrorCode.Unavailable,
                    "No dynamic SharpLink endpoint could connect.",
                    selected.Failure);
            }
            finally
            {
                if (Interlocked.Decrement(ref _initialConnectCoordinatorCount) == 0 &&
                    !_lifecycle.IsStopping && !_client._shutdownCts.IsCancellationRequested)
                {
                    // A sibling can release its current-generation initial reservation while this
                    // coordinator is active. Reconcile once the coordinator hand-off is complete.
                    _reconnect.EnsureMinimumReadyEndpoints();
                }
            }
        }

        private void TrackInitialDials(DynamicEndpointState[] endpoints, Task<InitialDialResult>[] attempts)
        {
            ArgumentOutOfRangeException.ThrowIfNotEqual(endpoints.Length, attempts.Length);
            lock (_gate)
            {
                for (var index = 0; index < attempts.Length; index++)
                    endpoints[index].InitialDialReservations++;
                for (var index = 0; index < attempts.Length; index++)
                {
                    _lifecycle.TrackTask(
                        ObserveInitialDialAsync(endpoints[index], attempts[index]),
                        "DynamicClusterInitialDialObserver");
                }
            }
        }

        private async Task ObserveInitialDialAsync(DynamicEndpointState endpoint, Task<InitialDialResult> attempt)
        {
            var shouldReconcile = false;
            try
            {
                _ = await attempt.ConfigureAwait(false);
                shouldReconcile = !_lifecycle.IsStopping;
            }
            catch (OperationCanceledException) when (_client._shutdownCts.IsCancellationRequested)
            {
            }
            finally
            {
                lock (_gate)
                    endpoint.InitialDialReservations--;
            }
            if (shouldReconcile && Volatile.Read(ref _initialConnectCoordinatorCount) == 0)
                _reconnect.EnsureMinimumReadyEndpoints();
        }

        protected override EndpointTopologyState<DynamicEndpointState> Topology => _current;
        protected override bool IsStopping => _lifecycle.IsStopping;
        protected override string TaskPrefix => "DynamicCluster";
        protected override int RetiringConnectionCountLocked => _connections.RetiringConnectionCount;
        protected override IReadOnlyList<DynamicEndpointState> OwnedEndpointsLocked => _current.States;
        protected override IReadOnlyCollection<ClientConnection> GetOwnedConnectionsLocked(DynamicEndpointState endpoint)
            => _connections.GetOwnedConnections(endpoint);
        protected override bool IsCurrentForRefreshLocked(DynamicEndpointState endpoint)
            => !endpoint.Retiring && IsCurrentLocked(endpoint);
        protected override int NonRetiringCountLocked(DynamicEndpointState endpoint)
            => _connections.NonRetiringConnectionCount(endpoint);
        protected override bool CanPublishLocked(DynamicEndpointState endpoint)
            => !endpoint.Retiring && IsCurrentLocked(endpoint) && !IsRetiringBudgetExceededLocked();
        protected override bool IsRetiring(DynamicEndpointState endpoint) => endpoint.Retiring;
        protected override void AddLocked(DynamicEndpointState endpoint, ClientConnection connection)
            => _connections.Add(endpoint, connection);
        protected override bool RemoveLocked(DynamicEndpointState endpoint, ClientConnection connection)
            => _connections.Remove(endpoint, connection);
        public override void TrackTask(Task task, string suffix) => _lifecycle.TrackTask(task, TaskPrefix + suffix);
        protected override void EnsureReconnect(DynamicEndpointState endpoint) => _reconnect.EnsureReconnect(endpoint);
        protected override void EnsureMinimumReadyEndpoints() => _reconnect.EnsureMinimumReadyEndpoints();
        protected override void PublishClientReadiness() => UpdateClientReadiness();

        protected override void OnDialFinishedLocked(DynamicEndpointState endpoint)
        {
            if (endpoint.Retiring && _connections.CanRelease(endpoint))
                ScheduleRetiredStateReleaseLocked(endpoint);
        }

        protected override void OnDisconnected(DynamicEndpointState endpoint)
        {
            if (endpoint.Retiring)
                ScheduleRetiredStateRelease(endpoint);
            else if (!IsStopping)
                _reconnect.EnsureReconnect(endpoint);
            if (!IsStopping)
                _reconnect.EnsureMinimumReadyEndpoints();
            UpdateClientReadiness();
        }

        private void UpdateClientReadiness()
        {
            if (ReadyConnectionCount != 0)
            {
                _client._readyTimestamp = _client._runtimeContext.TimeProvider.GetTimestamp();
                _client.TransitionTo(ClientDialPhase.Ready);
                return;
            }
            if (!_lifecycle.IsStopping && !_client._shutdownCts.IsCancellationRequested)
                _client.TransitionTo(ClientDialPhase.Reconnecting);
        }

        protected override void PublishReadySnapshotLocked(bool force = false)
        {
            _connections.PublishReadyConnections(_current.Current);
            var readiness = _current.PublishReadySnapshot(force);
            if (readiness.MembershipChanged)
            {
                SharpLinkTelemetry.AddClientReadyEndpoints(
                    readiness.ReadyEndpoints - _telemetryReadyEndpointCount);
                _telemetryReadyEndpointCount = readiness.ReadyEndpoints;
            }
            _client.PublishReadinessFacts(new ClientReadinessFacts(
                ActiveEndpoints: readiness.ActiveEndpoints,
                ReadyEndpoints: readiness.ReadyEndpoints,
                ReadyConnections: readiness.ReadyConnections,
                TargetReadyEndpoints: Math.Min(
                    _client._maximumReadinessWaitThreshold,
                    readiness.ActiveEndpoints)));
        }

        protected override DynamicEndpointState? FindEndpointLocked(ClientConnection connection)
            => _connections.FindEndpoint(connection);

        private bool IsCurrentLocked(DynamicEndpointState endpoint)
            => _current.IsCurrent(endpoint);

        private bool IsRetiringBudgetExceededLocked()
            => _connections.IsRetiringBudgetExceeded(_options.MaxRetiringConnections);

        protected override int TotalConnectionsLocked()
            => _connections.TotalActiveConnections(_current.States);

        protected override int CountConnections(Func<ClientConnection, int> count)
        {
            lock (_gate)
                return _connections.CountConnections(count);
        }

        private void ScheduleRetiredStateRelease(DynamicEndpointState endpoint)
        {
            lock (_gate)
            {
                if (_lifecycle.IsStopping)
                    return;
                ScheduleRetiredStateReleaseLocked(endpoint);
            }
        }

        private void ScheduleRetiredStateReleaseLocked(DynamicEndpointState endpoint)
            => _lifecycle.TrackTask(
                ReleaseRetiredStateAsync(endpoint),
                "DynamicClusterRetiredTopologyRelease");

        protected override void RetireAdmissionStateIfReleased(
            DynamicEndpointState endpoint,
            in SharpLinkEndpointCandidate candidate)
        {
            if (_client._endpointAdmissionPolicy is not ISharpLinkEndpointAdmissionLifecycle lifecycle)
                return;

            lock (_gate)
            {
                if (!endpoint.FactoryReleased)
                    return;
            }

            // A selector can retain a published snapshot while topology retirement releases the
            // generation. Its later admission attempt may recreate lazy policy state, so close
            // that stale acquisition after the connection lookup proves the snapshot unusable.
            lifecycle.Retire(candidate);
        }

        private async Task ReleaseRetiredStateAsync(DynamicEndpointState endpoint)
        {
            lock (_gate)
            {
                if (!endpoint.Retiring || endpoint.FactoryReleased || !_connections.CanRelease(endpoint))
                    return;
                endpoint.FactoryReleased = true;
                _connections.ReleaseEndpoint(endpoint);
                _current.RemoveState(endpoint);
                SharpLinkTelemetry.AddClientDrainingEndpoints(-1);
                _telemetryDrainingEndpointCount--;
            }
            if (_client._endpointAdmissionPolicy is ISharpLinkEndpointAdmissionLifecycle lifecycle)
            {
                var candidate = new SharpLinkEndpointCandidate(
                    endpoint.Configuration.Endpoint,
                    endpoint.ReadyConnectionCountProvider,
                    endpoint.ActiveCallCountProvider,
                    endpoint.Generation);
                lifecycle.Retire(candidate);
            }
            await DynamicClusterRuntimeLifecycle.DisposeFactoryQuietlyAsync(endpoint.Configuration.TransportFactory)
                .ConfigureAwait(false);
        }

        private DynamicClusterStopSnapshot DetachForStopLocked()
        {
            var states = _current.States;
            var connections = _connections.DetachAll();
            var stoppedFactories = states
                .Where(static state => !state.FactoryReleased)
                .Select(static state =>
                {
                    state.FactoryReleased = true;
                    return state.Configuration.TransportFactory;
                })
                .ToArray();
            _current.Clear();
            SharpLinkTelemetry.AddClientActiveEndpoints(-_telemetryActiveEndpointCount);
            SharpLinkTelemetry.AddClientReadyEndpoints(-_telemetryReadyEndpointCount);
            SharpLinkTelemetry.AddClientDrainingEndpoints(-_telemetryDrainingEndpointCount);
            _telemetryActiveEndpointCount = 0;
            _telemetryReadyEndpointCount = 0;
            _telemetryDrainingEndpointCount = 0;
            _client.PublishReadinessFacts(new ClientReadinessFacts(
                ActiveEndpoints: 0,
                ReadyEndpoints: 0,
                ReadyConnections: 0,
                TargetReadyEndpoints: 0));
            return new DynamicClusterStopSnapshot(connections, stoppedFactories);
        }

        public ValueTask DisposeResourcesAsync() => _lifecycle.DisposeResourcesAsync();

        private static bool SameGeneration(SharpLinkEndpoint left, SharpLinkEndpoint right)
            => Equals(left.Address, right.Address) && StringComparer.Ordinal.Equals(left.Authority, right.Authority);

        private bool HasUniqueFactoryOwnershipLocked(IEnumerable<DynamicEndpointState> created)
            => _current.HasUniqueFactoryOwnership(created);

        private HashSet<IClientTransportFactory> GetOwnedFactoriesLocked()
            => _current.GetOwnedFactories();
    }
}
