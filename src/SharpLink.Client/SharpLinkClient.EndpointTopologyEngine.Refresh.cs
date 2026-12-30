namespace SharpLink.Client;

internal sealed partial class SharpLinkClient
{
    private abstract partial class EndpointTopologyEngine<TEndpoint>
    {
        protected abstract IReadOnlyCollection<ClientConnection> GetOwnedConnectionsLocked(TEndpoint endpoint);
        protected virtual bool IsCurrentForRefreshLocked(TEndpoint endpoint) => true;

        public void RequestSessionRefresh(RpcSession session, ProtocolV2SessionRefreshRequested request)
            => new Pool(this).RequestSessionRefresh(session, request);

        public void TryAdvancePlannedSessionRefreshRetirement(ClientConnection source)
            => new Pool(this).TryAdvancePlannedSessionRefreshRetirement(source);

        protected bool CanPlanRefreshLocked()
        {
            // Even an idle source may admit a call while a replacement is handshaking.
            var planned = 0;
            var endpoints = OwnedEndpointsLocked;
            for (var i = 0; i < endpoints.Count; i++)
                foreach (var connection in GetOwnedConnectionsLocked(endpoints[i]))
                    if (connection.HasPlannedSessionRefreshRetirement)
                        planned++;
            return _options.MaxRetiringConnections == 0
                ? planned == 0
                : RetiringConnectionCountLocked + planned < _options.MaxRetiringConnections;
        }

        public readonly partial struct Pool
        {
            private bool CanPlanRefreshLocked()
                => _engine?.CanPlanRefreshLocked() ?? _owner.CanPlanFixedRefreshLocked();

            private ClientConnection? FindSourceLocked(RpcSession session)
            {
                if (_engine is null)
                {
                    foreach (var connection in _owner._connections)
                        if (ReferenceEquals(connection.Session, session))
                            return connection;
                    return null;
                }

                var endpoints = _engine.OwnedEndpointsLocked;
                for (var i = 0; i < endpoints.Count; i++)
                    foreach (var connection in _engine.GetOwnedConnectionsLocked(endpoints[i]))
                        if (ReferenceEquals(connection.Session, session))
                            return connection;
                return null;
            }

            private bool OwnsLocked(ClientConnection source, TEndpoint? endpoint)
                => _engine is null ? _owner._connections.Contains(source)
                    : endpoint is not null && ReferenceEquals(_engine.FindEndpointLocked(source), endpoint);

            private bool CanReplaceLocked(ClientConnection source, TEndpoint? endpoint)
                => OwnsLocked(source, endpoint) && source.CanAcceptCalls &&
                   (_engine is null || _engine.IsCurrentForRefreshLocked(endpoint!));

            public void RequestSessionRefresh(RpcSession session, ProtocolV2SessionRefreshRequested request)
            {
                lock (Gate)
                {
                    if (Stopping || session.ReverseTransport is not null ||
                        FindSourceLocked(session) is not { CanAcceptCalls: true } source)
                        return;
                    var debt = _owner._sessionRefreshDebt ??= [];
                    if (debt.TryGetValue(source, out var previous) &&
                        previous.ServerInstanceId == request.ServerInstanceId &&
                        request.DesiredGeneration <= previous.DesiredGeneration)
                        return;

                    debt[source] = request;
                    if (_owner._sessionRefreshWorker is not null)
                        return;
                    var worker = new object();
                    _owner._sessionRefreshWorker = worker;
                    var task = RunSessionRefreshRolloutAsync(worker, debt);
                    _owner.TrackFrameworkTask(task, _engine?.TaskPrefix + "SessionRefreshRollout");
                }
            }

            private async Task RunSessionRefreshRolloutAsync(
                object worker, OrderedDictionary<ClientConnection, ProtocolV2SessionRefreshRequested> debt)
            {
                var token = _owner._shutdownCts.Token;
                try
                {
                    while (!token.IsCancellationRequested)
                    {
                        ClientConnection? source = null;
                        TEndpoint? endpoint = null;
                        ProtocolV2SessionRefreshRequested request = default;
                        lock (Gate)
                        {
                            if (Stopping)
                                return;

                            var capacity = CanPlanRefreshLocked();
                            // Prune from the tail so removals cannot skip an entry.
                            // The last eligible source visited is the queue head.
                            for (var i = debt.Count - 1; i >= 0; i--)
                            {
                                var pair = debt.GetAt(i);
                                var candidate = pair.Key;
                                var generation = _engine?.FindEndpointLocked(candidate);
                                if (candidate.HasPlannedSessionRefreshRetirement || !CanReplaceLocked(candidate, generation))
                                {
                                    debt.RemoveAt(i);
                                    continue;
                                }
                                if (capacity)
                                    (source, endpoint, request) = (candidate, generation, pair.Value);
                            }
                            if (debt.Count == 0)
                            {
                                _owner._beforeSessionRefreshWorkerReleaseTestHook?.Invoke();
                                // Release atomically with the last scan so concurrent work
                                // can always find a worker or install its successor.
                                _owner._sessionRefreshWorker = null;
                                return;
                            }
                        }

                        if (source is not null)
                        {
                            // Both serial and parallel initialization can still roll
                            // back this member. Recheck ownership after that attempt
                            // settles, including retries picked up by the same worker.
                            if (_engine is null && Volatile.Read(ref _owner._connectTask) is { IsCompleted: false } initial)
                            {
                                _owner._beforeInitialRefreshWaitTestHook?.Invoke(initial);
                                await initial.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                                continue;
                            }

                            var origin = _owner.BeginCredentialAttempt();
                            try
                            {
                                await Task.Delay(Random.Shared.Next(10, 76), token).ConfigureAwait(false);
                                if (await ReplaceSessionAsync(source, endpoint, request, token, origin).ConfigureAwait(false))
                                {
                                    lock (Gate)
                                    {
                                        if (debt.TryGetValue(source, out var current) && current == request)
                                            debt.Remove(source);
                                    }
                                    continue;
                                }
                            }
                            catch (OperationCanceledException) when (token.IsCancellationRequested)
                            {
                                return;
                            }
                            catch (Exception exception)
                            {
                                using var scope = BeginSessionLogScope(_owner._logger, source.Session.Id);
                                LogDialFailure(_owner._logger, nameof(RunSessionRefreshRolloutAsync), exception, origin);
                            }

                            // Yield to every waiting source, keeping any newer request
                            // that arrived while this replacement was in flight.
                            lock (Gate)
                            {
                                if (debt.Count > 1 && debt.Remove(source, out var latest))
                                    debt.Add(source, latest);
                            }
                        }

                        await Task.Delay(Random.Shared.Next(250, 751), token).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                finally
                {
                    lock (Gate)
                    {
                        if (ReferenceEquals(worker, _owner._sessionRefreshWorker))
                            _owner._sessionRefreshWorker = null;
                    }
                }
            }

            private async Task<bool> ReplaceSessionAsync(
                ClientConnection source, TEndpoint? endpoint, ProtocolV2SessionRefreshRequested request,
                CancellationToken token, CredentialAttempt? credential)
            {
                lock (Gate)
                {
                    if (Stopping || !CanReplaceLocked(source, endpoint))
                        return true;
                    if (!CanPlanRefreshLocked())
                        return false;
                    if (endpoint is not null)
                        endpoint.ConnectingCount++;
                }

                var dial = new EndpointDial(_owner);
                ClientConnection? unpublished = null;
                try
                {
                    var replacement = await dial.OpenAsync(endpoint, token, credential).ConfigureAwait(false);
                    unpublished = replacement;
                    var reserved = false;
                    bool sourceGone, committed;
                    try
                    {
                        lock (Gate)
                        {
                            if (Stopping)
                                throw CreateConnectionClosedException("Client stopped while refreshing a session.");
                            sourceGone = !CanReplaceLocked(source, endpoint);
                            committed = !sourceGone && CanPlanRefreshLocked() &&
                                TryCommitReplacementLocked(dial, source, replacement, endpoint, request, out reserved);
                        }
                    }
                    finally
                    {
                        // Releasing the last admission may reenter retirement on the topology gate.
                        if (reserved)
                            replacement.ReleaseCallAdmissionReservation();
                    }

                    unpublished = null;
                    if (!committed)
                    {
                        if (_engine is null)
                            await replacement.DisposeAsync().ConfigureAwait(false);
                        else
                            await DisposeDisconnectedConnectionAsync(replacement).ConfigureAwait(false);
                        return sourceGone;
                    }

                    replacement.Session.PeerTransport?.PublishDialer();
                    TryAdvancePlannedSessionRefreshRetirement(source);
                    if (_engine is null)
                        _owner.PublishReadyState();
                    else
                        _engine.PublishClientReadiness();
                    return true;
                }
                catch (Exception exception)
                {
                    RecordFailure(dial, endpoint, exception, token);
                    await dial.RethrowAsync(exception, unpublished).ConfigureAwait(false);
                    throw new UnreachableException();
                }
                finally
                {
                    if (endpoint is not null && _engine is not null)
                    {
                        lock (Gate)
                        {
                            endpoint.ConnectingCount--;
                            _engine.OnDialFinishedLocked(endpoint);
                        }
                        // The replacement may have disconnected before its reservation
                        // was released. Reconcile again after the last slot is returned.
                        if (!Stopping)
                        {
                            _engine.EnsureReconnect(endpoint);
                            _engine.EnsureMinimumReadyEndpoints();
                        }
                    }
                }
            }

            private bool TryCommitReplacementLocked(
                EndpointDial dial, ClientConnection source, ClientConnection replacement,
                TEndpoint? endpoint, ProtocolV2SessionRefreshRequested request, out bool reserved)
            {
                reserved = false;
                AddLocked(endpoint, replacement);
                var committed = false;
                try
                {
                    _owner.ReconcileResponseCompressionPreferenceAfterReadyPublication(replacement.Session);
                    dial.StartSessionLoops(replacement);
                    if (!OwnsLocked(replacement, endpoint) || !replacement.CanAcceptCalls ||
                        !replacement.TryReserveSessionRefreshCommit())
                        return false;
                    reserved = true;
                    if (!replacement.TryCommitSessionRefreshRetirement(source))
                        return false;

                    committed = true;
                    CompleteSessionRefreshDebtLocked(_owner._sessionRefreshDebt!, source, replacement, request);
                    // A fixed reader can retain the old snapshot across the eligibility cut.
                    // Its anonymous reservation follows the redirect, while pinned calls fail.
                    if (endpoint is null)
                        _owner._afterSessionRefreshEligibilitySwapTestHook?.Invoke();
                    PublishLocked();
                    if (endpoint is not null)
                    {
                        endpoint.MarkReadyTimestamp(_owner._runtimeContext.TimeProvider.GetTimestamp());
                        _owner._afterSessionRefreshEligibilitySwapTestHook?.Invoke();
                    }
                    return true;
                }
                finally
                {
                    if (!committed)
                        RemoveLocked(endpoint, replacement);
                }
            }

            public void TryAdvancePlannedSessionRefreshRetirement(ClientConnection source)
            {
                TEndpoint? endpoint;
                lock (Gate)
                {
                    if (!source.HasPlannedSessionRefreshRetirement)
                        return;
                    // Stop takes ownership under this same gate, including
                    // replaced connections still serving a forward call. Its
                    // drain must not race a second, shorter retirement timer.
                    endpoint = _engine?.FindEndpointLocked(source);
                    if (Stopping || !OwnsLocked(source, endpoint))
                    {
                        source.CompletePlannedSessionRefreshRetirement();
                        return;
                    }
                    if (source.CallAdmissionReservationCount != 0 || source.ActiveCallCount != 0)
                        return;

                    source.CompletePlannedSessionRefreshRetirement();
                    source.MarkDraining();
                    if (!RemoveLocked(endpoint, source))
                        return;
                    PublishLocked();
                    _owner.QueueConnectionCleanup(source, _engine?.TaskPrefix + "SessionRefreshRetiredConnectionCleanup");
                }
                if (endpoint is not null && _engine is not null && !_engine.IsRetiring(endpoint))
                    _engine.EnsureReconnect(endpoint);
            }
        }
    }
}
