namespace SharpLink.Client;

internal sealed partial class SharpLinkClient
{
    /// <summary>
    /// Applies the same selection, admission, dial budget and publication rules to static and
    /// resolver-owned endpoints. Implementations supply the ownership store and recovery policy.
    /// The fixed pool shares EndpointDial and retains its direct, allocation-free selection path.
    /// </summary>
    private abstract class EndpointTopologyEngine<TEndpoint>(SharpLinkClient client, SharpLinkClusterOptions options)
        where TEndpoint : EndpointStateBase
    {
        protected readonly SharpLinkClient _client = client ?? throw new ArgumentNullException(nameof(client));
        protected readonly Lock _gate = new();
        protected readonly SharpLinkClusterOptions _options = options;
        protected abstract EndpointTopologyState<TEndpoint> Topology { get; }
        protected abstract bool IsStopping { get; }
        protected abstract string TaskPrefix { get; }
        protected abstract int RetiringConnectionCountLocked { get; }
        protected abstract IReadOnlyList<TEndpoint> OwnedEndpointsLocked { get; }
        protected abstract TEndpoint? FindEndpointLocked(ClientConnection connection);
        protected abstract int TotalConnectionsLocked();
        protected abstract int CountConnections(Func<ClientConnection, int> count);
        protected abstract int NonRetiringCountLocked(TEndpoint endpoint);
        protected abstract void AddLocked(TEndpoint endpoint, ClientConnection connection);
        protected abstract bool RemoveLocked(TEndpoint endpoint, ClientConnection connection);
        protected abstract void PublishReadySnapshotLocked(bool force = false);
        protected abstract void PublishClientReadiness();
        protected abstract void EnsureReconnect(TEndpoint endpoint);
        protected abstract void EnsureMinimumReadyEndpoints();
        protected abstract void OnDisconnected(TEndpoint endpoint);
        public abstract void TrackTask(Task task, string suffix);
        protected virtual bool CanPublishLocked(TEndpoint endpoint) => true;
        protected virtual bool IsRetiring(TEndpoint endpoint) => false;
        protected virtual void OnDialFinishedLocked(TEndpoint endpoint) { }
        protected virtual void RetireAdmissionStateIfReleased(TEndpoint endpoint, in SharpLinkEndpointCandidate candidate) { }

        public SharpLinkClusterOptions Options => _options;
        public abstract void MarkConnectionDraining(ClientConnection connection);

        public bool HasInFlightConnections()
        {
            lock (_gate)
            {
                var states = OwnedEndpointsLocked;
                for (var i = 0; i < states.Count; i++)
                    if (states[i].ConnectingCount != 0)
                        return true;
                return false;
            }
        }

        public bool TryBeginResizeRetirement(ClientConnection connection)
        {
            // Resize and GoAway share a single retirement budget. Reenter the owner transition
            // under its gate to avoid losing the slot between the capacity check and the cut.
            lock (_gate)
            {
                if (!connection.CanAcceptCalls || (connection.ActiveCallCount != 0 &&
                    RetiringConnectionCountLocked >= _options.MaxRetiringConnections))
                    return false;
                MarkConnectionDraining(connection);
                return connection.State != ClientConnectionState.Ready;
            }
        }

        public int ReadyConnectionCount => Topology.ReadyConnectionCount;

        public int PendingCallCount => CountConnections(static connection => connection.PendingCalls.Count);

        public int ActiveCallCount => CountConnections(static connection => connection.ActiveCallCount);

        public int ActiveStreamCount => CountConnections(static connection =>
            connection.Session.StreamManager.ActiveStreamCount);

        public SharpLinkEndpointSelectionPolicySnapshot GetEndpointSelectionPolicySnapshot()
            => Topology.GetEndpointSelectionPolicySnapshot();

        public void UpdateLoadBalancing(SharpLinkLoadBalancingStrategy strategy)
            => Topology.UpdateLoadBalancing(strategy);

        public void UpdateEndpointSelector(ISharpLinkEndpointSelector selector)
            => Topology.UpdateEndpointSelector(selector);

        public ClientConnection? GetReadyConnection(
            RpcMethodDescriptor? method,
            scoped Span<EndpointRetrySelectionState> retrySelection,
            AttemptOutcomeState? attemptOutcome,
            bool reserveCall = true,
            PreparedBindingSite? prepared = null,
            bool deferAdmissionDenial = false)
        {
            var snapshot = Topology.SelectionSnapshot;
            var selectionPolicy = Topology.CaptureSelectionPolicy();
            var endpoints = snapshot.Endpoints;
            if (endpoints.Length == 0)
            {
                SharpLinkTelemetry.RecordSelectionFailure("no_ready_endpoint");
                throw new SharpLinkException(SharpLinkErrorCode.Unavailable, "No SharpLink endpoint is ready.");
            }

            ulong unprepared = 0;
            if (prepared is not null)
                for (var i = 0; i < endpoints.Length; i++)
                    if (!prepared.CanSelectFrom(endpoints[i].ReadyConnections))
                        unprepared |= 1UL << i;
            var excluded = unprepared;
            if (!retrySelection.IsEmpty)
                excluded |= retrySelection[0].GetExcludedMask(snapshot, endpoints.Length, unprepared);
            var all = endpoints.Length == 64 ? ulong.MaxValue : (1UL << endpoints.Length) - 1;
            var policyDenied = false;
            var reservationMissed = false;
            for (var attempt = 0; attempt < endpoints.Length; attempt++)
            {
                if (prepared is not null && excluded == all)
                    break;
                var selectedIndex = Topology.SelectEndpoint(snapshot, selectionPolicy, excluded);
                if ((uint)selectedIndex >= (uint)endpoints.Length || (excluded & (1UL << selectedIndex)) != 0)
                {
                    throw new SharpLinkException(
                        SharpLinkErrorCode.FailedPrecondition,
                        "The endpoint selector returned an unavailable candidate index.");
                }
                var candidate = snapshot.Candidates[selectedIndex];
                if (method is not null && attemptOutcome is not null && !attemptOutcome.TryAcquire(candidate))
                {
                    policyDenied = true;
                    if (!retrySelection.IsEmpty)
                        retrySelection[0].Exclude(snapshot, selectedIndex);
                    excluded |= 1UL << selectedIndex;
                    continue;
                }
                var connection = EndpointSelectionKernel.SelectConnection(endpoints[selectedIndex].ReadyConnections, reserveCall, prepared);
                if (!retrySelection.IsEmpty)
                    retrySelection[0].Exclude(snapshot, selectedIndex);
                if (connection is not null)
                {
                    // Expansion opens transport only. It does not add the new Session to an existing prepared cohort.
                    if (reserveCall && connection.ActiveCallCount != 0)
                        EnsureExpansion(endpoints[selectedIndex]);
                    return connection;
                }
                reservationMissed = true;
                attemptOutcome?.CompleteWithoutPending(
                    PendingCallCompletionReason.ConnectionClosed,
                    CreateConnectionClosedException("The selected endpoint connection is no longer ready."));
                RetireAdmissionStateIfReleased(endpoints[selectedIndex], candidate);
                excluded |= 1UL << selectedIndex;
            }

            SharpLinkTelemetry.RecordSelectionFailure("no_admitted_connection");
            if (deferAdmissionDenial && policyDenied && !reservationMissed)
                return null;
            throw CreateUnadmittedClusterException();
        }

        public bool TryGetEndpointCandidate(ClientConnection connection, out SharpLinkEndpointCandidate candidate)
        {
            lock (_gate)
            {
                var endpoint = FindEndpointLocked(connection);
                if (endpoint is null)
                {
                    candidate = default;
                    return false;
                }

                candidate = endpoint.Candidate;
                return true;
            }
        }

        public void HandleConnectionFailure(ClientConnection connection, Exception exception)
        {
            ArgumentNullException.ThrowIfNull(connection);
            ArgumentNullException.ThrowIfNull(exception);
            TEndpoint? endpoint;
            lock (_gate)
            {
                if (IsStopping)
                    return;
                endpoint = FindEndpointLocked(connection);
            }
            if (endpoint is not null)
                HandleDisconnected(endpoint, connection, exception);
        }

        protected async Task<InitialDialResult> TryConnectOneAfterInitialReservationAsync(
            TEndpoint endpoint,
            CancellationToken cancellationToken,
            Task startGate)
        {
            await startGate.ConfigureAwait(false);
            var origin = _client.BeginCredentialAttempt();
            try
            {
                await ConnectOneAsync(endpoint, cancellationToken, origin).ConfigureAwait(false);
                return default;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || _client._shutdownCts.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                return new InitialDialResult(exception, origin);
            }
        }

        protected async Task ConnectOneAsync(
            TEndpoint endpoint, CancellationToken cancellationToken, CredentialAttempt? credential)
        {
            lock (_gate)
            {
                if (IsStopping || _client._shutdownCts.IsCancellationRequested)
                {
                    if (endpoint is StaticClientRuntimeEndpointState)
                        throw CreateConnectionClosedException("Client has stopped.");
                    return;
                }
                if (!CanDialLocked(endpoint))
                    return;
                endpoint.ConnectingCount++;
            }

            var ownsDialReservation = true;
            var dial = new EndpointDial(_client);
            ClientConnection? unpublished = null;
            Exception? connectFailure = null;
            try
            {
                var connection = await dial.OpenAsync(endpoint, cancellationToken, credential).ConfigureAwait(false);
                unpublished = connection;
                connection.Session.OnDisconnected += exception => HandleDisconnected(
                    endpoint, connection, exception ?? CreateConnectionClosedException("Transport closed."));

                lock (_gate)
                {
                    if (IsStopping || _client._shutdownCts.IsCancellationRequested || !CanPublishLocked(endpoint))
                        throw CreateConnectionClosedException("Client stopped or endpoint generation retired while connecting.");
                    AddLocked(endpoint, connection);
                    // Convert a connecting slot to an owned connection before publishing a snapshot.
                    // Reentrant readiness callbacks must never charge this connection twice.
                    endpoint.ConnectingCount--;
                    ownsDialReservation = false;
                    try
                    {
                        PublishReadySnapshotLocked();
                        _client.ReconcileResponseCompressionPreferenceAfterReadyPublication(connection.Session);
                        if (endpoint.ReadyConnections.Length != 0)
                            endpoint.MarkReadyTimestamp(_client._runtimeContext.TimeProvider.GetTimestamp());
                        dial.StartSessionLoops(connection);
                    }
                    catch
                    {
                        RemoveLocked(endpoint, connection);
                        PublishReadySnapshotLocked();
                        throw;
                    }
                    unpublished = null;
                }
                PublishClientReadiness();
                EnsureMinimumReadyEndpoints();
            }
            catch (Exception exception)
            {
                connectFailure = exception;
                if (exception is not OperationCanceledException ||
                    (!cancellationToken.IsCancellationRequested && !_client._shutdownCts.IsCancellationRequested))
                {
                    _client.RecordClusterConnectionFailure(dial.Stage, exception, endpoint.FailureKey);
                }
            }
            finally
            {
                lock (_gate)
                {
                    if (ownsDialReservation)
                        endpoint.ConnectingCount--;
                    OnDialFinishedLocked(endpoint);
                }
            }
            if (connectFailure is not null)
                await dial.RethrowAsync(connectFailure, unpublished).ConfigureAwait(false);
        }

        protected void HandleDisconnected(TEndpoint endpoint, ClientConnection connection, Exception exception)
        {
            connection.ObserveFatalFailureForAdmission();
            lock (_gate)
            {
                if (IsStopping || !RemoveLocked(endpoint, connection))
                    return;
                PublishReadySnapshotLocked();
                if (endpoint.ReadyConnections.Length == 0 && !IsRetiring(endpoint))
                {
                    var policy = _client.CaptureReconnectPolicy().Policy;
                    if (_client.HasReachedReconnectStableWindow(endpoint.ReadyTimestamp, endpoint.HasReadyTimestamp, policy))
                        endpoint.ReconnectDelayTicks = policy.InitialDelay.Ticks;
                    endpoint.ClearReadyTimestamp();
                }
                _client.QueueConnectionCleanup(connection, TaskPrefix + "DisconnectedConnectionCleanup", exception);
            }
            OnDisconnected(endpoint);
        }

        private bool CanDialLocked(TEndpoint endpoint)
            => CanPublishLocked(endpoint) && TotalConnectionsLocked() < _options.MaxConnections &&
               NonRetiringCountLocked(endpoint) + endpoint.ConnectingCount < _options.MaxConnectionsPerEndpoint;

        private void EnsureExpansion(TEndpoint endpoint)
        {
            lock (_gate)
            {
                if (IsStopping || endpoint.ExpansionTask is { IsCompleted: false } || !CanDialLocked(endpoint))
                    return;

                endpoint.ExpansionTask = ExpandAsync(endpoint);
                TrackTask(endpoint.ExpansionTask, "Expansion");
            }
        }

        private async Task ExpandAsync(TEndpoint endpoint)
        {
            var origin = _client.BeginCredentialAttempt();
            try
            {
                await ConnectOneAsync(endpoint, _client._shutdownCts.Token, origin).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_client._shutdownCts.IsCancellationRequested)
            {
            }
            catch (Exception exception)
            {
                LogDialFailure(_client._logger, nameof(ExpandAsync), exception, origin);
                if (endpoint.ReadyConnections.Length == 0)
                    EnsureReconnect(endpoint);
            }
        }
    }
}
