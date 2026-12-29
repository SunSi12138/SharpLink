namespace SharpLink.Client;

internal sealed partial class SharpLinkClient
{
    private EndpointTopologyEngine<EndpointStateBase>.Pool FixedPool => new(this);

    private Task<ClientConnection?> ConnectOneAsync(
        CancellationToken cancellationToken, CredentialAttempt? credential, bool initialBatch = false)
        => FixedPool.ConnectOneAsync(null, cancellationToken, credential, initialBatch);

    private abstract partial class EndpointTopologyEngine<TEndpoint>
    {
        // A value view over the actual owner. Fixed clients need neither a cluster, a
        // separate connection collection nor delegates for the physical pool operations.
        public readonly partial struct Pool
        {
            private readonly SharpLinkClient _owner;
            private readonly EndpointTopologyEngine<TEndpoint>? _engine;

            public Pool(SharpLinkClient owner) => (_owner, _engine) = (owner, null);

            public Pool(EndpointTopologyEngine<TEndpoint> engine)
                => (_owner, _engine) = (engine._client, engine);

            private Lock Gate => _engine?._gate ?? _owner._poolGate;

            private bool Stopping => (_engine?.IsStopping ?? _owner._poolStopping) ||
                _owner._shutdownCts.IsCancellationRequested || Volatile.Read(ref _owner._stopStarted) != 0;

            private void AddLocked(TEndpoint? endpoint, ClientConnection connection)
            {
                if (_engine is null)
                    _owner._connections.Add(connection);
                else
                    _engine.AddLocked(endpoint!, connection);
            }

            private bool RemoveLocked(TEndpoint? endpoint, ClientConnection connection)
                => _engine is null
                    ? _owner._connections.Remove(connection)
                    : _engine.RemoveLocked(endpoint!, connection);

            private void PublishLocked()
            {
                if (_engine is null)
                    _owner.PublishReadySnapshotLocked();
                else
                    _engine.PublishReadySnapshotLocked();
            }

            private void RecordFailure(EndpointDial dial, TEndpoint? endpoint, Exception failure, CancellationToken token)
            {
                if (endpoint is not null && (failure is not OperationCanceledException ||
                    (!token.IsCancellationRequested && !_owner._shutdownCts.IsCancellationRequested)))
                {
                    _owner.RecordClusterConnectionFailure(dial.Stage, failure, endpoint.FailureKey);
                }
            }

            public async Task<ClientConnection?> ConnectOneAsync(
                TEndpoint? endpoint, CancellationToken cancellationToken, CredentialAttempt? credential,
                bool initialBatch = false)
            {
                if (_engine is not null)
                {
                    lock (Gate)
                    {
                        if (Stopping)
                        {
                            if (endpoint is StaticClientRuntimeEndpointState)
                                throw CreateConnectionClosedException("Client has stopped.");
                            return null;
                        }
                        if (!_engine.CanDialLocked(endpoint!))
                            return null;
                        endpoint!.ConnectingCount++;
                    }
                }

                var dial = new EndpointDial(_owner);
                ClientConnection? unpublished = null;
                var reserved = endpoint is not null;
                Exception failure;
                try
                {
                    var connection = await dial.OpenAsync(endpoint, cancellationToken, credential).ConfigureAwait(false);
                    unpublished = connection;
                    TaskCompletionSource<bool>? published = null;
                    bool surplus;
                    lock (Gate)
                    {
                        if (Stopping || (_engine is not null && !_engine.CanPublishLocked(endpoint!)))
                            throw CreateConnectionClosedException("Client stopped or endpoint generation retired while connecting.");

                        // A fixed pool may shrink while its initial batch is handshaking.
                        surplus = _engine is null &&
                            _owner.CountReadyConnectionsLocked() >= _owner._connectionPoolOptions.MaxConnections;
                        if (surplus && !initialBatch)
                            throw new InvalidOperationException("The connection pool is already at capacity.");
                        if (!surplus)
                        {
                            AddLocked(endpoint, connection);
                            // Reentrant readiness observers must never charge both the dial
                            // reservation and the owned connection for the same physical slot.
                            if (endpoint is not null)
                            {
                                endpoint.ConnectingCount--;
                                reserved = false;
                            }
                            try
                            {
                                PublishLocked();
                                _owner.ReconcileResponseCompressionPreferenceAfterReadyPublication(connection.Session);
                                if (endpoint is not null && endpoint.ReadyConnections.Length != 0)
                                    endpoint.MarkReadyTimestamp(_owner._runtimeContext.TimeProvider.GetTimestamp());
                                if (initialBatch)
                                    published = new(TaskCreationOptions.RunContinuationsAsynchronously);
                                dial.StartSessionLoops(connection, published?.Task);
                            }
                            catch
                            {
                                published?.TrySetResult(false);
                                RemoveLocked(endpoint, connection);
                                PublishLocked();
                                throw;
                            }
                        }
                    }

                    if (published is not null)
                    {
                        // User notification must run outside the gate for a parallel batch.
                        try
                        {
                            connection.Session.NotifyConnected();
                            published.SetResult(true);
                        }
                        catch
                        {
                            try { _owner.RemoveReadyConnection(connection); }
                            finally { published.TrySetResult(false); }
                            throw;
                        }
                    }

                    unpublished = null;
                    if (surplus)
                    {
                        await connection.DisposeAsync().ConfigureAwait(false);
                        return null;
                    }
                    connection.Session.PeerTransport?.PublishDialer();
                    _engine?.PublishClientReadiness();
                    _engine?.EnsureMinimumReadyEndpoints();
                    return connection;
                }
                catch (Exception exception)
                {
                    failure = exception;
                    RecordFailure(dial, endpoint, exception, cancellationToken);
                }
                finally
                {
                    if (endpoint is not null)
                    {
                        lock (Gate)
                        {
                            if (reserved)
                                endpoint.ConnectingCount--;
                            _engine!.OnDialFinishedLocked(endpoint);
                        }
                    }
                }

                // Release the dial reservation before running arbitrary transport cleanup.
                await dial.RethrowAsync(failure, unpublished).ConfigureAwait(false);
                throw new UnreachableException();
            }
        }
    }
}
