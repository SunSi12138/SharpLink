using EndpointState = SharpLink.Client.StaticClientRuntimeEndpointState;

namespace SharpLink.Client;

internal sealed partial class SharpLinkClient
{
    /// <summary>
    /// Owns static multi-endpoint transport state without introducing nested SharpLinkClient instances.
    /// The enclosing client continues to own the proxy, interceptor, codec, pending-call and session pipeline.
    /// </summary>
    private sealed partial class StaticClusterRuntime : EndpointTopologyEngine<EndpointState>, IEndpointClusterRuntime
    {
        private readonly EndpointState[] _endpoints;
        private readonly StaticClusterTopologyState _topology;
        private readonly HashSet<ClientConnection> _retiringConnections = [];
        private Task? _connectTask;
        private CredentialAttempt? _initialCredential;
        private Task? _stopTask;
        private int _reconnectCursor;
        private int _initialDialReservations;
        private int _initialConnectCoordinatorCount;
        private int _stopping;

        private int TargetReadyEndpointCount => Math.Min(_options.MinReadyEndpoints, _endpoints.Length);

        public StaticClusterRuntime(
            SharpLinkClient client,
            StaticClientRuntimeTopologyComposition topology)
            : base(client, topology?.ClusterOptions ?? throw new ArgumentNullException(nameof(topology)))
        {
            _endpoints = topology.EndpointStates;
            _topology = new StaticClusterTopologyState(
                topology.LoadBalancingStrategy,
                topology.EndpointSelector,
                _client._logger);
            SharpLinkTelemetry.AddClientActiveEndpoints(_endpoints.Length);
        }

        public ClientConnection[] CaptureOwnedConnections()
        {
            lock (_gate)
                return _endpoints.SelectMany(static endpoint => endpoint.Connections).ToArray();
        }

        public void BeginStop()
        {
            lock (_gate)
                Volatile.Write(ref _stopping, 1);
        }

        public ValueTask ConnectAsync(CancellationToken cancellationToken, out CredentialAttempt? credential)
        {
            credential = null;
            Task task;
            lock (_gate)
            {
                if (Volatile.Read(ref _client._stopStarted) != 0 ||
                    Volatile.Read(ref _stopping) != 0 ||
                    _client._shutdownCts.IsCancellationRequested)
                    return ValueTask.FromException(CreateConnectionClosedException("Client has stopped."));
                if (ReadyConnectionCount != 0)
                    return ValueTask.CompletedTask;
                _client.TransitionTo(ClientDialPhase.Connecting);
                // A cluster initialization attempt belongs to the client, not to the first caller.
                // Individual callers still observe their own cancellation through WaitAsync below.
                if (_connectTask is null || _connectTask.IsFaulted || _connectTask.IsCanceled)
                {
                    var origin = _client.BeginCredentialAttempt();
                    var initial = ConnectInitialAsync(_client._shutdownCts.Token, origin);
                    (_connectTask, _initialCredential) = (initial, origin);
                    _client.TrackFrameworkTask(
                        _connectTask,
                        "StaticClusterInitialConnect",
                        TaskObservationMode.ExternallyObserved);
                }
                else if (_connectTask.IsCompleted)
                {
                    (_connectTask, _initialCredential) = (WaitForRecoveryAsync(), null);
                    _client.TrackFrameworkTask(
                        _connectTask,
                        "StaticClusterRecoveryWait",
                        TaskObservationMode.ExternallyObserved);
                }
                (task, credential) = (_connectTask, _initialCredential);
            }
            return cancellationToken.CanBeCanceled ? new ValueTask(task.WaitAsync(cancellationToken)) : new ValueTask(task);
        }

        public override void MarkConnectionDraining(ClientConnection connection)
        {
            ArgumentNullException.ThrowIfNull(connection);
            EndpointState? endpoint;
            var retireImmediately = false;
            var forceClose = false;
            lock (_gate)
            {
                if (Volatile.Read(ref _stopping) != 0)
                    return;
                endpoint = FindEndpointLocked(connection);
                if (endpoint is null)
                    return;
                connection.MarkDraining();
                if (connection.ActiveCallCount == 0)
                {
                    endpoint.Connections.Remove(connection);
                    PublishReadySnapshotLocked();
                    retireImmediately = true;
                }
                else if (_retiringConnections.Add(connection) &&
                         _retiringConnections.Count > _options.MaxRetiringConnections)
                {
                    _retiringConnections.Remove(connection);
                    endpoint.Connections.Remove(connection);
                    PublishReadySnapshotLocked();
                    forceClose = true;
                }
                else
                {
                    PublishReadySnapshotLocked();
                }
                if (forceClose)
                {
                    _client.QueueConnectionCleanup(connection, "StaticClusterForcedRetirementCleanup",
                        CreateConnectionClosedException("The static cluster retiring-connection budget was exhausted."));
                }
                else if (retireImmediately)
                {
                    _client.QueueConnectionCleanup(connection, "StaticClusterRetiredConnectionCleanup");
                }
            }

            EnsureReconnect(endpoint);
            if (ReadyConnectionCount == 0)
                _client.TransitionTo(ClientDialPhase.Reconnecting);
        }

        public void RetireDrainingConnectionIfIdle(ClientConnection connection)
        {
            if (connection.State != ClientConnectionState.Draining || connection.ActiveCallCount != 0)
                return;
            EndpointState? endpoint;
            lock (_gate)
            {
                if (Volatile.Read(ref _stopping) != 0)
                    return;
                endpoint = FindEndpointLocked(connection);
                if (endpoint is null)
                    return;
                if (!endpoint.Connections.Remove(connection))
                    return;
                _retiringConnections.Remove(connection);
                PublishReadySnapshotLocked();
                _client.QueueConnectionCleanup(connection, "StaticClusterIdleConnectionCleanup");
            }
            EnsureReconnect(endpoint);
        }

        public ValueTask StopAsync()
        {
            lock (_gate)
            {
                // StopCore can synchronously fail pending calls; never inherit this topology lock.
                _stopTask ??= Task.Run(StopCoreAsync);
                return new ValueTask(_stopTask);
            }
        }

        private async Task ConnectInitialAsync(CancellationToken cancellationToken, CredentialAttempt? credential)
        {
            Interlocked.Increment(ref _initialConnectCoordinatorCount);
            try
            {
                InitialDialResult selected = default;
                var parallelism = Math.Min(Math.Min(TargetReadyEndpointCount, _endpoints.Length), 4);
                var nextEndpoint = 0;
                var remaining = new List<Task<InitialDialResult>>(parallelism);
                while (nextEndpoint < parallelism)
                {
                    var endpoint = _endpoints[nextEndpoint++];
                    var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    var attempt = TryConnectOneAfterInitialReservationAsync(endpoint, cancellationToken, startGate.Task);
                    TrackInitialDials([attempt]);
                    remaining.Add(attempt);
                    startGate.TrySetResult();
                }

                while (remaining.Count != 0)
                {
                    var completed = await Task.WhenAny(remaining).ConfigureAwait(false);
                    remaining.Remove(completed);
                    if (selected.Failure is null) selected = await completed.ConfigureAwait(false);
                    if (ReadyConnectionCount != 0)
                    {
                        EnsureMinimumReadyEndpoints();
                        return;
                    }

                    if (nextEndpoint >= _endpoints.Length)
                        continue;

                    var endpoint = _endpoints[nextEndpoint++];
                    var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    var attempt = TryConnectOneAfterInitialReservationAsync(endpoint, cancellationToken, startGate.Task);
                    TrackInitialDials([attempt]);
                    remaining.Add(attempt);
                    startGate.TrySetResult();
                }

                PublishClientReadiness();
                EnsureMinimumReadyEndpoints();
                if (ReadyConnectionCount == 0)
                {
                    _client.TransitionTo(ClientDialPhase.Faulted);
                    credential?.Select(selected.Origin);
                    throw new SharpLinkException(
                        SharpLinkErrorCode.Unavailable,
                        "No static SharpLink endpoint could connect.",
                        selected.Failure);
                }
            }
            finally
            {
                if (Interlocked.Decrement(ref _initialConnectCoordinatorCount) == 0 &&
                    Volatile.Read(ref _stopping) == 0 && !_client._shutdownCts.IsCancellationRequested)
                {
                    // Observers defer reconciliation while a coordinator is active.
                    // The last one must account for reservations released by its siblings.
                    EnsureMinimumReadyEndpoints();
                }
            }
        }

        private async Task WaitForRecoveryAsync()
        {
            while (true)
            {
                if (Volatile.Read(ref _stopping) != 0 || _client._shutdownCts.IsCancellationRequested)
                    throw new OperationCanceledException(_client._shutdownCts.Token);
                if (Volatile.Read(ref _client._stopStarted) != 0)
                    throw new OperationCanceledException(_client._shutdownCts.Token);
                if (ReadyConnectionCount != 0)
                    return;

                EnsureMinimumReadyEndpoints();
                var signal = Volatile.Read(ref _client._readySignal).Task;
                if (ReadyConnectionCount != 0)
                    return;
                await signal.ConfigureAwait(false);
            }
        }

        private void TrackInitialDials(IEnumerable<Task<InitialDialResult>> attempts)
        {
            var tracked = attempts.ToArray();
            lock (_gate)
            {
                _initialDialReservations += tracked.Length;
                foreach (var attempt in tracked)
                {
                    _client.TrackFrameworkTask(
                        ObserveInitialDialAsync(attempt),
                        "StaticClusterInitialDialObserver");
                }
            }
        }

        private async Task ObserveInitialDialAsync(Task<InitialDialResult> attempt)
        {
            var shouldReconcile = false;
            try
            {
                _ = await attempt.ConfigureAwait(false);
                shouldReconcile = Volatile.Read(ref _stopping) == 0;
            }
            catch (OperationCanceledException) when (_client._shutdownCts.IsCancellationRequested)
            {
            }
            finally
            {
                lock (_gate)
                {
                    _initialDialReservations--;
                }
            }

            if (shouldReconcile && Volatile.Read(ref _initialConnectCoordinatorCount) == 0)
                EnsureMinimumReadyEndpoints();
        }

        protected override EndpointTopologyState<EndpointState> Topology => _topology;
        protected override bool IsStopping => Volatile.Read(ref _stopping) != 0;
        protected override string TaskPrefix => "StaticCluster";
        protected override int RetiringConnectionCountLocked => _retiringConnections.Count;
        protected override IReadOnlyList<EndpointState> OwnedEndpointsLocked => _endpoints;
        protected override IReadOnlyCollection<ClientConnection> GetOwnedConnectionsLocked(EndpointState endpoint)
            => endpoint.Connections;
        protected override int NonRetiringCountLocked(EndpointState endpoint) => endpoint.NonRetiringConnectionCount;
        protected override void AddLocked(EndpointState endpoint, ClientConnection connection)
            => endpoint.Connections.Add(connection);
        public override void TrackTask(Task task, string suffix) => _client.TrackFrameworkTask(task, TaskPrefix + suffix);

        protected override bool RemoveLocked(EndpointState endpoint, ClientConnection connection)
        {
            if (!endpoint.Connections.Remove(connection))
                return false;
            _retiringConnections.Remove(connection);
            return true;
        }

        protected override void OnDisconnected(EndpointState endpoint)
        {
            if (IsStopping)
                return;
            _client.TransitionTo(ReadyConnectionCount == 0 ? ClientDialPhase.Reconnecting : ClientDialPhase.Ready);
            EnsureReconnect(endpoint);
            EnsureMinimumReadyEndpoints();
        }

        protected override void EnsureMinimumReadyEndpoints()
        {
            List<EndpointState>? missing = null;
            lock (_gate)
            {
                if (Volatile.Read(ref _stopping) != 0)
                    return;
                var readyCount = _topology.ReadyEndpointCount;
                var availableCapacity = _options.MaxConnections - TotalConnectionsLocked();
                var activeReconnects = _endpoints.Count(static endpoint => endpoint.ReconnectTask is { IsCompleted: false });
                var activeInitialDials = _initialDialReservations;
                var remaining = Math.Min(TargetReadyEndpointCount - readyCount - activeReconnects - activeInitialDials, availableCapacity);
                var start = unchecked((uint)Interlocked.Increment(ref _reconnectCursor));
                for (var offset = 0; remaining > 0 && offset < _endpoints.Length; offset++)
                {
                    var index = (int)((start + (uint)offset) % (uint)_endpoints.Length);
                    var endpoint = _endpoints[index];
                    if (endpoint.ReadyConnections.Length != 0 ||
                        endpoint.NonRetiringConnectionCount + endpoint.ConnectingCount != 0 ||
                        endpoint.ReconnectTask is { IsCompleted: false })
                    {
                        continue;
                    }
                    (missing ??= []).Add(endpoint);
                    remaining--;
                }
            }

            if (missing is null)
                return;
            for (var index = 0; index < missing.Count; index++)
                EnsureReconnect(missing[index]);
        }

        protected override void EnsureReconnect(EndpointState endpoint)
        {
            lock (_gate)
            {
                var activeReconnects = _endpoints.Count(static candidate => candidate.ReconnectTask is { IsCompleted: false });
                if (endpoint.ReconnectTask is { IsCompleted: false } || !NeedsReconnectLocked(endpoint) ||
                    activeReconnects >= TargetReadyEndpointCount - _topology.ReadyEndpointCount)
                {
                    return;
                }
                endpoint.ReconnectTask = ReconnectAsync(endpoint);
                _client.TrackFrameworkTask(endpoint.ReconnectTask, "StaticClusterReconnect");
            }
        }

        private async Task ReconnectAsync(EndpointState endpoint)
        {
            try
            {
                var complete = false;
                while (!complete)
                {
                    ReconnectPolicyGeneration generation;
                    TimeSpan baseDelay;
                    lock (_gate)
                    {
                        if (!NeedsReconnectLocked(endpoint))
                            break;
                        generation = _client.CaptureReconnectPolicy();
                        baseDelay = ResolveReconnectDelay(endpoint.ReconnectDelayTicks, generation.Policy);
                    }

                    var origin = _client.BeginCredentialAttempt();
                    try
                    {
                        if (!await _client.WaitForReconnectDelayAsync(
                                baseDelay, generation, _client._shutdownCts.Token).ConfigureAwait(false))
                        {
                            continue;
                        }

                        bool shouldConnect;
                        lock (_gate)
                            shouldConnect = NeedsReconnectLocked(endpoint);
                        if (!shouldConnect)
                            break;

                        SharpLinkTelemetry.ReconnectAttempt();
                        await ConnectOneAsync(endpoint, _client._shutdownCts.Token, origin).ConfigureAwait(false);
                        var completionPolicy = generation.Policy;
                        lock (_gate)
                        {
                            if (_client.IsCurrentReconnectPolicyGeneration(generation))
                            {
                                endpoint.ReconnectDelayTicks = ResolveReconnectCompletionDelay(
                                    baseDelay,
                                    endpoint.ReadyConnections.Length != 0,
                                    completionPolicy).Ticks;
                            }
                        }
                        complete = true;
                    }
                    catch (OperationCanceledException) when (_client._shutdownCts.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (Exception exception)
                    {
                        LogDialFailure(_client._logger, nameof(ReconnectAsync), exception, origin);
                        var completionPolicy = generation.Policy;
                        lock (_gate)
                        {
                            if (_client.IsCurrentReconnectPolicyGeneration(generation))
                            {
                                endpoint.ReconnectDelayTicks = ResolveReconnectCompletionDelay(
                                    baseDelay,
                                    reconnected: false,
                                    completionPolicy).Ticks;
                            }
                        }
                        complete = true;
                    }
                }
            }
            finally
            {
                lock (_gate)
                    endpoint.ReconnectTask = null;
            }
            if (Volatile.Read(ref _stopping) == 0 && !_client._shutdownCts.IsCancellationRequested)
                EnsureMinimumReadyEndpoints();
        }

        protected override void PublishClientReadiness()
        {
            if (ReadyConnectionCount == 0)
                return;
            _client._readyTimestamp = _client._runtimeContext.TimeProvider.GetTimestamp();
            _client.TransitionTo(ClientDialPhase.Ready);
        }

        protected override void PublishReadySnapshotLocked(bool force = false)
        {
            for (var index = 0; index < _endpoints.Length; index++)
                _endpoints[index].PublishReadyConnections();

            var publication = _topology.PublishReadySnapshot(_endpoints);
            if (publication.ReadyEndpointDelta != 0)
                SharpLinkTelemetry.AddClientReadyEndpoints(publication.ReadyEndpointDelta);
            _client.PublishReadinessFacts(new ClientReadinessFacts(
                ActiveEndpoints: _endpoints.Length,
                ReadyEndpoints: publication.ReadyEndpoints,
                ReadyConnections: publication.ReadyConnections,
                TargetReadyEndpoints: TargetReadyEndpointCount));
        }

        protected override EndpointState? FindEndpointLocked(ClientConnection connection)
        {
            for (var index = 0; index < _endpoints.Length; index++)
                if (_endpoints[index].Connections.Contains(connection))
                    return _endpoints[index];
            return null;
        }

        protected override int TotalConnectionsLocked()
        {
            var count = 0;
            for (var index = 0; index < _endpoints.Length; index++)
                count += _endpoints[index].NonRetiringConnectionCount + _endpoints[index].ConnectingCount;
            return count;
        }

        private bool NeedsReconnectLocked(EndpointState endpoint)
            => Volatile.Read(ref _stopping) == 0 && !_client._shutdownCts.IsCancellationRequested &&
               _topology.ReadyEndpointCount < TargetReadyEndpointCount &&
               TotalConnectionsLocked() < _options.MaxConnections &&
               endpoint.NonRetiringConnectionCount + endpoint.ConnectingCount == 0;

        protected override int CountConnections(Func<ClientConnection, int> count)
        {
            lock (_gate)
            {
                var result = 0;
                for (var index = 0; index < _endpoints.Length; index++)
                    foreach (var connection in _endpoints[index].Connections)
                        result += count(connection);
                return result;
            }
        }

        private async Task StopCoreAsync()
        {
            Interlocked.Exchange(ref _stopping, 1);
            var cleanupFailures = new List<Exception>();
            ClientConnection[] connections;
            lock (_gate)
            {
                connections = [.. _endpoints.SelectMany(static endpoint => endpoint.Connections)];
                for (var index = 0; index < _endpoints.Length; index++)
                    _endpoints[index].Connections.Clear();
                _retiringConnections.Clear();
                var previousReadyEndpoints = _topology.Clear();
                if (previousReadyEndpoints != 0)
                    SharpLinkTelemetry.AddClientReadyEndpoints(-previousReadyEndpoints);
                _client.PublishReadinessFacts(new ClientReadinessFacts(
                    ActiveEndpoints: _endpoints.Length,
                    ReadyEndpoints: 0,
                    ReadyConnections: 0,
                    TargetReadyEndpoints: TargetReadyEndpointCount));
            }
            SharpLinkTelemetry.AddClientActiveEndpoints(-_endpoints.Length);
            var stopping = CreateConnectionClosedException("Client is stopping.");
            for (var index = 0; index < connections.Length; index++)
            {
                connections[index].Fail(stopping);
                try { await DisposeConnectionAsync(connections[index]).ConfigureAwait(false); }
                catch (Exception exception) { cleanupFailures.Add(exception); }
            }
            ThrowCleanupFailures(cleanupFailures);
        }

        public async ValueTask DisposeResourcesAsync()
        {
            var cleanupFailures = new List<Exception>();
            for (var index = 0; index < _endpoints.Length; index++)
            {
                try { await _endpoints[index].Configuration.TransportFactory.DisposeAsync().ConfigureAwait(false); }
                catch (Exception exception) { cleanupFailures.Add(exception); }
            }
            ThrowCleanupFailures(cleanupFailures);
        }

        private static void ThrowCleanupFailures(List<Exception> failures)
        {
            if (failures.Count == 0)
                return;
            if (failures.Count == 1)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failures[0]).Throw();
            throw new AggregateException(failures);
        }

        private static async Task DisposeConnectionAsync(ClientConnection connection)
        {
            try { await connection.DisposeAsync().ConfigureAwait(false); }
            catch (Exception exception) when (exception is IOException or SocketException or ObjectDisposedException) { }
        }
    }
}
