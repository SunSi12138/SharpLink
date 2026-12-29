namespace SharpLink.Client;

internal sealed partial class SharpLinkClient
{
    /// <summary>
    /// One staged connection attempt for any topology, including planned session replacement.
    /// Once OpenAsync returns, the caller owns the unpublished connection. Before that point,
    /// the dial retains the transport or session for cleanup after releasing the budget slot.
    /// </summary>
    private sealed class EndpointDial(SharpLinkClient client)
    {
        private ITransportConnection? _transport;
        private RpcSession? _session;

        public SharpLinkConnectionFailureStage Stage { get; private set; } = SharpLinkConnectionFailureStage.Dial;
        private CancellationToken SessionToken { get; set; }

        public async ValueTask<ClientConnection> OpenAsync(
            EndpointStateBase? endpoint, CancellationToken cancellationToken, CredentialAttempt? credential)
        {
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken, client._shutdownCts.Token);
            var factory = endpoint?.Configuration.TransportFactory ?? client.transportFactory;
            _transport = await client.ConnectTransportAsync(factory, attempt.Token).ConfigureAwait(false);
            if (_transport is ITransportSecurityInfo securityInfo)
                LogTlsEstablished(client._logger, securityInfo.Protocol, securityInfo.CipherSuite);

            Stage = SharpLinkConnectionFailureStage.Handshake;
            _session = new RpcSession(
                _transport,
                new RpcSessionCreationOptions(
                    RpcSessionRole.Client,
                    client._runtimeContext,
                    client._rpcSessionFlushOptions,
                    client._requestCompressionPolicy));
            _transport = null;
            await client.CompleteHandshakeAsync(_session, attempt.Token, cancellationToken, credential)
                .ConfigureAwait(false);

            Stage = SharpLinkConnectionFailureStage.Readiness;
            if (client._beforeReadyPublicationTestHook is not null)
                await client._beforeReadyPublicationTestHook(attempt.Token).ConfigureAwait(false);

            // Authentication and overflow binds use the handshake budget. The
            // first Ping can complete before the response reader even starts.
            _session.MarkActive();
            var lifetime = CancellationTokenSource.CreateLinkedTokenSource(client._shutdownCts.Token);
            try
            {
                SessionToken = lifetime.Token;
                var connection = new ClientConnection(
                    client, _session, lifetime, client._protocolOptions.MaxPendingRequestsPerConnection,
                    client._runtimeContext, endpoint?.Configuration.Endpoint.Id, endpoint?.ConnectionGeneration ?? 0);
                // Include refresh and initial connections in the same fatal-admission fence.
                _session.OnDisconnected += connection.OnTransportDisconnected;
                _session = null;
                return connection;
            }
            catch
            {
                lifetime.Dispose();
                throw;
            }
        }

        // All topologies register loops under the same owner gate as connection publication.
        // A parallel fixed-pool batch defers NotifyConnected and both loops until the gate is free.
        public void StartSessionLoops(ClientConnection connection, Task<bool>? publication = null)
        {
            if (publication is null)
                connection.Session.NotifyConnected();
            Track(publication is null
                ? client.RunHeartbeatSendLoopAsync(connection, SessionToken)
                : client.StartInitialSessionLoopAsync(publication, connection, SessionToken, heartbeat: true),
                "HeartbeatSendLoop");
            Track(publication is null
                ? client.RunProcessRequestLoopAsync(connection, SessionToken)
                : client.StartInitialSessionLoopAsync(publication, connection, SessionToken, heartbeat: false),
                "ProcessRequestLoop");
        }

        private void Track(Task task, string name)
        {
            if (client._cluster is { } cluster)
                cluster.TrackTask(task, name);
            else
                client.TrackFrameworkTask(task, name);
        }

        public Task RethrowAsync(Exception exception, ClientConnection? connection)
            => client.RethrowAfterFailedConnectionCleanupAsync(exception, _transport, connection, _session);
    }
}
