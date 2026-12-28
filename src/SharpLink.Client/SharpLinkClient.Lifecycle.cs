namespace SharpLink.Client;

internal sealed partial class SharpLinkClient
{
    private CredentialAttempt? _initialCredential;

    public ValueTask ConnectAsync(CancellationToken cancellationToken = default)
        => ConnectCoreAsync(cancellationToken, out _);

    private ValueTask ConnectCoreAsync(CancellationToken cancellationToken, out CredentialAttempt? credential)
    {
        credential = null;
        if (_cluster is not null)
            return _cluster.ConnectAsync(cancellationToken, out credential);

        Task connectTask;
        TaskCompletionSource? launch = null;
        lock (_stateGate)
        {
            if (DialPhase == ClientDialPhase.Ready && PendingInitialBatch is null)
                return ValueTask.CompletedTask;
            if (DialPhase is ClientDialPhase.Draining or ClientDialPhase.Stopped ||
                _shutdownCts.IsCancellationRequested)
            {
                return ValueTask.FromException(CreateConnectionClosedException("Client has stopped."));
            }

            if (_connectTask is not { IsCompleted: false })
            {
                // Recovery belongs to the existing dial loop, not to any waiting caller.
                if (_reconnectTask is { IsCompleted: false })
                    return new ValueTask(WaitForPublishedReadinessAsync(1, cancellationToken).AsTask());

                TransitionTo(ClientDialPhase.Connecting);
                // The initialization attempt belongs to the client. A caller may cancel only its
                // WaitAsync below; shutdown remains the operation's lifetime boundary.
                var origin = BeginCredentialAttempt();
                if (_connectionPoolOptions.MaxConcurrentInitialConnections > 1)
                    launch = new(TaskCreationOptions.RunContinuationsAsynchronously);
                var initial = ConnectInitialAsync(CancellationToken.None, origin, launch?.Task);
                (_connectTask, _initialCredential) = (initial, origin);
                TrackFrameworkTask(
                    _connectTask,
                    "InitialConnect",
                    TaskObservationMode.ExternallyObserved);
            }
            (connectTask, credential) = (_connectTask, _initialCredential);
        }

        // Publish the shared task before parallel handshakes can trigger recovery or refresh.
        launch?.SetResult();
        return cancellationToken.CanBeCanceled
            ? new ValueTask(connectTask.WaitAsync(cancellationToken))
            : new ValueTask(connectTask);
    }

    private async Task ConnectInitialAsync(CancellationToken cancellationToken, CredentialAttempt? credential, Task? launch)
    {
        var connected = new List<ClientConnection>(_connectionPoolOptions.MinConnections);
        try
        {
            if (launch is null)
            {
                for (var index = 0; index < _connectionPoolOptions.MinConnections; index++)
                    if (await ConnectOneAsync(cancellationToken, credential).ConfigureAwait(false) is { } connection)
                        connected.Add(connection);
            }
            else
            {
                await launch.ConfigureAwait(false);
                await ConnectInitialBatchesAsync(connected, cancellationToken, credential).ConfigureAwait(false);
            }
            PublishReadyState();
        }
        catch (Exception connectException)
        {
            List<Exception>? cleanupExceptions = null;
            for (var index = 0; index < connected.Count; index++)
            {
                RemoveReadyConnection(connected[index]);
                try
                {
                    await connected[index].DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception cleanupException)
                {
                    (cleanupExceptions ??= []).Add(cleanupException);
                }
            }
            if (!_shutdownCts.IsCancellationRequested)
                TransitionTo(ClientDialPhase.Faulted);
            if (cleanupExceptions is not null)
            {
                cleanupExceptions.Insert(0, connectException);
                throw new AggregateException(cleanupExceptions);
            }
            throw;
        }
    }

    private async Task<ClientConnection?> ConnectOneAsync(
        CancellationToken cancellationToken,
        CredentialAttempt? credential,
        bool initialBatch = false)
    {
        using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            _shutdownCts.Token);
        RpcSession? session = null;
        ITransportConnection? connection = null;
        try
        {
            connection = await ConnectTransportAsync(transportFactory, attemptCts.Token).ConfigureAwait(false);
            if (connection is ITransportSecurityInfo securityInfo)
                LogTlsEstablished(_logger, securityInfo.Protocol, securityInfo.CipherSuite);
            session = new RpcSession(
                connection,
                new RpcSessionCreationOptions(
                    RpcSessionRole.Client,
                    _runtimeContext,
                    _rpcSessionFlushOptions,
                    _requestCompressionPolicy));
            connection = null;

            await CompleteHandshakeAsync(session, attemptCts.Token, cancellationToken, credential).ConfigureAwait(false);
            if (_beforeReadyPublicationTestHook is not null)
                await _beforeReadyPublicationTestHook(attemptCts.Token).ConfigureAwait(false);

            var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(_shutdownCts.Token);
            var clientConnection = new ClientConnection(
                this,
                session,
                sessionCts,
                _protocolOptions.MaxPendingRequestsPerConnection,
                _runtimeContext);
            var readySession = clientConnection.Session;
            readySession.OnDisconnected += exception => HandleDisconnected(
                clientConnection,
                exception ?? CreateConnectionClosedException("Transport closed."));

            Exception? poolException = null;
            TaskCompletionSource<bool>? published = null;
            var surplus = false;
            lock (_poolGate)
            {
                if (_poolStopping || _shutdownCts.IsCancellationRequested || Volatile.Read(ref _stopStarted) != 0)
                {
                    poolException = CreateConnectionClosedException("Client stopped while connecting.");
                }
                else if (CountReadyConnectionsLocked() >= _connectionPoolOptions.MaxConnections)
                {
                    // Runtime sizing can lower the cap while the batch is handshaking.
                    if (initialBatch)
                        surplus = true;
                    else
                        poolException = new InvalidOperationException("The connection pool is already at capacity.");
                }
                else
                {
                    _connections.Add(clientConnection);
                    PublishReadySnapshotLocked();
                    try
                    {
                        ReconcileResponseCompressionPreferenceAfterReadyPublication(readySession);
                    }
                    catch (Exception exception)
                    {
                        _connections.Remove(clientConnection);
                        PublishReadySnapshotLocked();
                        poolException = exception;
                    }
                    if (poolException is not null)
                        goto PublicationFailed;
                    if (initialBatch)
                        published = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    else
                        readySession.NotifyConnected();
                    var token = sessionCts.Token;
                    TrackFrameworkTask(published is null
                        ? RunHeartbeatSendLoopAsync(clientConnection, token)
                        : StartInitialSessionLoopAsync(published.Task, clientConnection, token, heartbeat: true),
                        "HeartbeatSendLoop");
                    TrackFrameworkTask(published is null
                        ? RunProcessRequestLoopAsync(clientConnection, token)
                        : StartInitialSessionLoopAsync(published.Task, clientConnection, token, heartbeat: false),
                        "ProcessRequestLoop");
                PublicationFailed:;
                }
            }
            if (published is not null)
            {
                try
                {
                    readySession.NotifyConnected();
                }
                catch (Exception error)
                {
                    RemoveReadyConnection(clientConnection);
                    poolException = error;
                }
                finally
                {
                    published.SetResult(poolException is null);
                }
            }
            if (poolException is not null || surplus)
            {
                session = null;
                await clientConnection.DisposeAsync().ConfigureAwait(false);
                if (poolException is not null)
                    throw poolException;
                return null;
            }
            session = null;
            return clientConnection;
        }
        catch (Exception exception)
        {
            await RethrowAfterFailedConnectionCleanupAsync(
                exception,
                connection,
                clientConnection: null,
                session).ConfigureAwait(false);
            throw new UnreachableException();
        }
    }

    private static async Task RethrowAfterFailedConnectionCleanupAsync(
        Exception primaryException,
        ITransportConnection? transport,
        ClientConnection? clientConnection,
        RpcSession? session)
    {
        try
        {
            if (transport is not null)
                await transport.DisposeAsync().ConfigureAwait(false);
            if (clientConnection is not null)
                await clientConnection.DisposeAsync().ConfigureAwait(false);
            else if (session is not null)
                await session.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception cleanupException)
        {
            throw new AggregateException(primaryException, cleanupException);
        }

        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(primaryException).Throw();
        throw new UnreachableException();
    }

    private async Task CompleteHandshakeAsync(
        RpcSession session,
        CancellationToken operationCancellation,
        CancellationToken propagatedCancellation,
        CredentialAttempt? credential)
    {
        using var handshakeTimeout = new CancellationTokenSource(
            _protocolOptions.HandshakeTimeout,
            _runtimeContext.TimeProvider);
        using var handshakeCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            operationCancellation,
            handshakeTimeout.Token);
        Exception? handshakeException;
        try
        {
            handshakeException = await ProcessHandshakeAsync(session, handshakeCancellation.Token, credential)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (handshakeCancellation.IsCancellationRequested)
        {
            handshakeException = new OperationCanceledException(handshakeCancellation.Token);
        }

        if (handshakeException is OperationCanceledException)
        {
            if (propagatedCancellation.IsCancellationRequested)
                throw new OperationCanceledException(propagatedCancellation);
            if (handshakeTimeout.IsCancellationRequested)
            {
                throw new SharpLinkException(
                    SharpLinkErrorCode.Unavailable,
                    $"RPC handshake timed out after {_protocolOptions.HandshakeTimeout}.");
            }
            throw CreateConnectionClosedException("Client stopped during handshake.");
        }
        if (handshakeException is not null)
            throw handshakeException;
    }

    private void PublishReadyState()
    {
        lock (_stateGate)
        {
            if (_shutdownCts.IsCancellationRequested || ReadyConnectionCount == 0)
                return;
            if (!_hasReconnectReadyTimestamp)
            {
                _readyTimestamp = _runtimeContext.TimeProvider.GetTimestamp();
                _hasReconnectReadyTimestamp = true;
            }
            TransitionTo(ClientDialPhase.Ready);
        }
    }

    private void PublishReadySnapshotLocked()
    {
        var snapshot = new ClientConnection[_connections.Count];
        var index = 0;
        foreach (var candidate in _connections)
        {
            if (candidate.CanAcceptCalls)
                snapshot[index++] = candidate;
        }
        if (index != snapshot.Length)
            Array.Resize(ref snapshot, index);
        Volatile.Write(ref _readyConnections, snapshot);
        PublishReadinessFacts(new ClientReadinessFacts(
            ActiveEndpoints: 1,
            ReadyEndpoints: snapshot.Length == 0 ? 0 : 1,
            ReadyConnections: snapshot.Length,
            TargetReadyEndpoints: 1));
    }

    private int CountReadyConnectionsLocked()
    {
        var count = 0;
        foreach (var candidate in _connections)
        {
            if (candidate.CanAcceptCalls)
                count++;
        }
        return count;
    }

    private static bool IsExpectedCancellation(Exception ex, CancellationToken ct)
        => ex is OperationCanceledException && ct.IsCancellationRequested;

    private static bool IsTransportFault(Exception ex)
        => ex is IOException or ObjectDisposedException or SocketException or
            SharpLinkException { Code: SharpLinkErrorCode.ConnectionClosed };

    private async Task RunHeartbeatSendLoopAsync(ClientConnection connection, CancellationToken ct)
    {
        var session = connection.Session;
        try
        {
            await HeartbeatSendLoop(connection, ct);
        }
        catch (Exception ex) when (IsExpectedCancellation(ex, ct))
        {
        }
        catch (Exception ex)
        {
            using var sessionScope = BeginSessionLogScope(_logger, session.Id);
            if (!IsTransportFault(ex))
                LogClientBackgroundLoopUnhandledException(_logger, nameof(HeartbeatSendLoop), ex);
            HandleDisconnected(connection, IsTransportFault(ex)
                ? CreateConnectionClosedException("Transport closed.", ex)
                : ex);
        }
    }

    private async Task RunProcessRequestLoopAsync(ClientConnection connection, CancellationToken ct)
    {
        var session = connection.Session;
        try
        {
            await ProcessRequestLoop(connection, ct);
        }
        catch (Exception ex) when (IsExpectedCancellation(ex, ct))
        {
        }
        catch (Exception ex)
        {
            if (ex is SharpLinkException { Code: SharpLinkErrorCode.ProtocolViolation })
                SharpLinkTelemetry.RecordProtocolFailure("client");
            using var sessionScope = BeginSessionLogScope(_logger, session.Id);
            if (!IsTransportFault(ex))
                LogClientBackgroundLoopUnhandledException(_logger, nameof(ProcessRequestLoop), ex);
            HandleDisconnected(connection, IsTransportFault(ex)
                ? CreateConnectionClosedException("Transport closed.", ex)
                : ex);
        }
    }

    private async Task<Exception?> ProcessHandshakeAsync(RpcSession session, CancellationToken ct, CredentialAttempt? credential)
    {
        var authPayload = ReadOnlyMemory<byte>.Empty;
        if (_authenticator is not null)
        {
            try { authPayload = await _authenticator.CreatePayloadAsync(ct).ConfigureAwait(false); }
            catch (Exception error)
            {
                credential?.Record(error);
                throw;
            }
        }
        if (authPayload.Length > _protocolOptions.MaxMetadataBytes)
        {
            throw new SharpLinkException(
                SharpLinkErrorCode.ResourceExhausted,
                $"Authentication payload exceeds {_protocolOptions.MaxMetadataBytes} bytes.");
        }
        var compressionProviders = _runtimeContext.Compression.ProviderBindings;
        session.ConfigureVersionCoordination(VersionCoordinationMode);
        var negotiationPolicy = ProtocolV2ContractManifestNegotiation.CreateImplementedPolicy(
            _protocolOptions.MaxFramePayloadBytes,
            _runtimeContext.FlowControl.StreamReceiveWindowBytes,
            _runtimeContext.FlowControl.ConnectionReceiveWindowBytes,
            compressionProviders,
            enableSessionRefresh: session.SupportsSessionRefreshReplacement,
            enableVersionCoordination: session.HandshakeVersionCoordinationPolicy != VersionCoordinationPolicy.Disabled);
        var handshakePreference = CaptureResponseCompressionPreference();
        var handshakeRequest = ProtocolV2Negotiator.CreateClientOffer(
            negotiationPolicy,
            ProtocolV2Capabilities.ContractManifest,
            authPayload,
            handshakePreference.Generation,
            handshakePreference.Allowed);
        await session.SendHandshakeRequestAndFlushAsync(handshakeRequest, _protocolOptions, ct).ConfigureAwait(false);

        var reader = session.Input;
        Exception? handshakeException = null;
        NegotiatedSessionOptions? negotiated = null;
        ProtocolV2ContractManifest? manifest = null;
        var handshakeCompleted = false;
        while (session.IsConnected && !ct.IsCancellationRequested)
        {
            var result = await reader.ReadAsync(ct);
            var buffer = result.Buffer;
            try
            {
                while (session.IsConnected &&
                       !ct.IsCancellationRequested &&
                       session.TryReadInboundFrame(
                           ref buffer, _protocolOptions, out var header, out var payload))
                {
                    SharpLinkTelemetry.RecordReceivedBytes(ProtocolV2Constants.HeaderBytes + payload.Length);
                    session.EnsureInboundFrameAllowed(header.Type);
                    try
                    {
                        if (header.Type == ProtocolV2FrameType.HandshakeResponse)
                        {
                            if (negotiated is not null || manifest is not null)
                            {
                                handshakeException = CreateProtocolViolationException(
                                    "Received duplicate or out-of-order HandshakeResponse.");
                            }
                            else if ((header.Flags & ProtocolV2FrameFlags.Error) == 0)
                            {
                                var response = ProtocolV2PayloadCodec.ReadHandshakeResponse(payload, _protocolOptions);
                                negotiated = ProtocolV2Negotiator.ValidateServerResponse(
                                    handshakeRequest,
                                    response,
                                    negotiationPolicy);
                                if (!session.TryCompleteHandshake(negotiated))
                                {
                                    handshakeException = CreateProtocolViolationException(
                                        "The handshake result was already completed or the session terminated.");
                                }
                                else
                                {
                                    session.InitializeClientResponseCompressionPreference(handshakePreference);
                                }
                            }
                            else
                            {
                                var error = ProtocolV2PayloadCodec.ReadError(
                                    payload, header.Flags, _protocolOptions.MaxErrorMessageBytes);
                                handshakeException = new SharpLinkException(
                                    error.Code,
                                    error.DetailCode,
                                    error.Message);
                                if (error.Code is SharpLinkErrorCode.AuthenticationRejected or
                                    SharpLinkErrorCode.AuthenticationExpired or
                                    SharpLinkErrorCode.AuthorizationDenied or
                                    SharpLinkErrorCode.PermissionDenied)
                                {
                                    SharpLinkTelemetry.RecordAuthenticationFailure("client");
                                }
                            }
                        }
                        else if (header.Type == ProtocolV2FrameType.ContractManifest)
                        {
                            if (negotiated is null || manifest is not null)
                            {
                                handshakeException = CreateProtocolViolationException(
                                    "Received duplicate or out-of-order ContractManifest during handshake.");
                            }
                            else
                            {
                                manifest = ProtocolV2ContractManifestCodec.Read(payload, _protocolOptions);
                                PublishRemoteContractManifest(session, manifest);
                                handshakeCompleted = true;
                            }
                        }
                        else
                        {
                            handshakeException = CreateProtocolViolationException(
                                "Received unexpected packet during handshake.");
                        }
                    }
                    catch (SharpLinkException exception)
                    {
                        handshakeException = exception;
                    }

                    if (handshakeException is not null)
                        handshakeCompleted = true;

                    if (handshakeCompleted)
                        break;
                }
            }
            finally
            {
                reader.AdvanceTo(buffer.Start, handshakeCompleted ? buffer.Start : buffer.End);
            }

            if (handshakeCompleted)
            {
                if (handshakeException is SharpLinkException { Code: SharpLinkErrorCode.ProtocolViolation })
                    SharpLinkTelemetry.RecordProtocolFailure("client");
                return handshakeException;
            }

            if (result.IsCompleted)
                break;
        }

        return ct.IsCancellationRequested
            ? new OperationCanceledException(ct)
            : CreateConnectionClosedException("Server disconnected during handshake.");
    }

    private async Task ProcessRequestLoop(ClientConnection connection, CancellationToken ct)
    {
        var session = connection.Session;
        var reader = session.Input;
        using var sessionScope = BeginSessionLogScope(_logger, session.Id);

        while (session.IsConnected && !ct.IsCancellationRequested)
        {
            ReadResult result = await reader.ReadAsync(ct);
            var buffer = result.Buffer;
            try
            {
                while (session.IsConnected &&
                       !ct.IsCancellationRequested &&
                       session.TryReadInboundFrame(ref buffer, _protocolOptions, out var header, out var payload))
                {
                    SharpLinkTelemetry.RecordReceivedBytes(ProtocolV2Constants.HeaderBytes + payload.Length);
                    session.MarkActive();
                    session.EnsureInboundFrameAllowed(header.Type);
                    IRpcByteBufferWriter? decodedOwner = null;
                    try
                    {
                        payload = session.DecodeInboundPayload(
                            header.Type, header.Flags, payload, ct, out decodedOwner);
                    }
                    catch (SharpLinkException exception) when (
                        exception.Code is SharpLinkErrorCode.DataLoss or SharpLinkErrorCode.Internal)
                    {
                        var requestId = unchecked((long)header.RequestId);
                        if (header.Type == ProtocolV2FrameType.Response)
                        {
                            connection.PendingCalls.DispatchError(requestId, exception);
                        }
                        else if (header.Type == ProtocolV2FrameType.StreamData)
                        {
                            var streamId = RpcSession.ReadCompressedStreamId(payload);
                            if (streamId == 0)
                            {
                                connection.PendingCalls.TryComplete(
                                    requestId,
                                    PendingCallCompletionReason.StreamDecodeFailure,
                                    exception);
                            }
                            else
                            {
                                session.StreamManager.CompleteStream(requestId, streamId, exception);
                            }
                        }
                        continue;
                    }

                    try
                    {
                        switch (header.Type)
                        {
                            case ProtocolV2FrameType.Ping:
                                await session.SendPongWithBackpressureAsync(
                                    ReadMonotonicTimestamp(payload), ct).ConfigureAwait(false);
                                break;
                            case ProtocolV2FrameType.Pong:
                                DebugLogServerHeartbeatReceived(_logger);
                                break;
                            case ContractBindingWire.BindAck:
                                session.OnContractBindAck(header.RequestId, payload);
                                break;
                            case ContractBindingWire.TargetDeclarationReply:
                                session.OnVersionTargetDeclarationReply(header.RequestId, payload);
                                break;
                            case ContractBindingWire.InventoryQuery:
                                await HandleVersionInventoryAsync(session, header.RequestId,
                                    ContractBindingWire.ReadInventoryQueryAuthority(payload), ct).ConfigureAwait(false);
                                break;
                            case ContractBindingWire.InventoryReply:
                                session.OnVersionInventoryReply(header.RequestId, payload);
                                break;
                            case ContractBindingWire.Invalidated:
                                session.OnPreparedBindingInvalidated(payload);
                                break;
                            case ContractBindingWire.Coordination:
                                if (session.OnVersionCoordination(header.RequestId, payload, () => VersionCoordinationMode) is { } offer)
                                    TrackFrameworkTask(offer, "NStudyOfferAdmission");
                                break;
                            case ProtocolV2FrameType.ResponseCompressionPreferenceAck:
                                session.ApplyResponseCompressionPreferenceAck(
                                    ProtocolV2PayloadCodec.ReadResponseCompressionPreferenceAck(payload).AppliedGeneration);
                                break;
                            case ProtocolV2FrameType.Cancel:
                                _ = session.ReadNegotiatedCancelReason(payload);
                                DebugLogServerCancelIgnored(_logger);
                                break;
                            case ProtocolV2FrameType.Response:
                                DispatchRpc(connection, unchecked((long)header.RequestId), header.Flags, ref payload);
                                break;
                            case ProtocolV2FrameType.HealthResponse:
                                DispatchHealthResponse(connection, unchecked((long)header.RequestId), ref payload);
                                break;
                            case ProtocolV2FrameType.ContractManifest:
                                PublishRemoteContractManifest(
                                    session,
                                    ProtocolV2ContractManifestCodec.Read(payload, _protocolOptions));
                                break;
                            case ProtocolV2FrameType.StreamData:
                                var streamRequestId = unchecked((long)header.RequestId);
                                if (connection.PendingCalls.TryAcceptStreamData(streamRequestId))
                                {
                                    var dispatchTask = DispatchStreamChunkAsync(session, streamRequestId, payload);
                                    if (!dispatchTask.IsCompletedSuccessfully)
                                        await dispatchTask;
                                }
                                break;
                            case ProtocolV2FrameType.StreamComplete:
                                DispatchStreamComplete(
                                    connection, unchecked((long)header.RequestId), header.Flags, payload, _protocolOptions);
                                break;
                            case ProtocolV2FrameType.WindowUpdate:
                                session.ApplyWindowUpdate(
                                    unchecked((long)header.RequestId),
                                    ProtocolV2PayloadCodec.ReadWindowUpdate(payload));
                                break;
                            case ProtocolV2FrameType.GoAway:
                                if (payload.Length < sizeof(ulong))
                                    throw CreateProtocolViolationException("GoAway last accepted request ID is truncated.");
                                var goAwayError = ProtocolV2PayloadCodec.ReadError(
                                    payload.Slice(sizeof(ulong)),
                                    header.Flags | ProtocolV2FrameFlags.Error,
                                    _protocolOptions.MaxErrorMessageBytes);
                                MarkConnectionDraining(connection);
                                using (BeginRequestLogScope(_logger, unchecked((long)header.RequestId)))
                                    LogClientDisconnectedWithError(
                                        _logger,
                                        new SharpLinkException(
                                            goAwayError.Code,
                                            goAwayError.DetailCode,
                                            goAwayError.Message));
                                break;
                            case ProtocolV2FrameType.HandshakeRequest:
                            case ProtocolV2FrameType.HandshakeResponse:
                            case ProtocolV2FrameType.ResponseCompressionPreferenceUpdate:
                            case ProtocolV2FrameType.Request:
                            case ProtocolV2FrameType.HealthCheck:
                            default:
                                SharpLinkTelemetry.RecordProtocolFailure("client");
                                HandleDisconnected(connection, CreateProtocolViolationException("Received unexpected packet from server."));
                                return;
                        }
                    }
                    finally
                    {
                        session.ReturnDecodedPayload(decodedOwner);
                    }
                }

                if (result.IsCompleted)
                    break;
            }
            finally
            {
                try
                {
                    reader.AdvanceTo(buffer.Start, buffer.End);
                }
                catch (InvalidOperationException) when (
                    !session.IsConnected || ct.IsCancellationRequested)
                {
                    // Transport teardown can complete a StreamPipeReader after ReadAsync
                    // returns. The buffer is already terminal and has no remaining owner.
                }
                catch (InvalidOperationException exception)
                {
                    // Transport disposal may complete the reader after ReadAsync returns but
                    // before this iteration releases its buffer. Normalize that pipe-level
                    // race to the connection error observed by every other close path.
                    throw CreateConnectionClosedException(
                        "Transport reader completed while processing a response.",
                        exception);
                }
            }
        }

        HandleDisconnected(connection, CreateConnectionClosedException("Server disconnected."));
    }

    private async Task HeartbeatSendLoop(ClientConnection connection, CancellationToken ct)
    {
        var session = connection.Session;
        var timeProvider = _runtimeContext.TimeProvider;
        using var sessionScope = BeginSessionLogScope(_logger, session.Id);
        var lastPingTimestamp = timeProvider.GetTimestamp();
        long previousIdleId = 0;
        var sendImmediately = true;

        while (!ct.IsCancellationRequested)
        {
            var configuration = CaptureHeartbeatConfiguration();
            if (!sendImmediately)
            {
                if (session.TimeSinceLastActivity > configuration.Timeout || !session.IsConnected)
                {
                    LogServerHeartbeatTimeout(_logger);
                    await session.DisposeAsync();
                    HandleDisconnected(connection, CreateHeartbeatTimeoutException("Server heartbeat timeout."));
                    break;
                }

                var elapsedSincePing = timeProvider.GetElapsedTime(lastPingTimestamp);
                if (elapsedSincePing < configuration.Interval)
                {
                    var remaining = configuration.Interval - elapsedSincePing;
                    if (!await WaitForHeartbeatScheduleAsync(
                            remaining,
                            configuration,
                            ct).ConfigureAwait(false))
                    {
                        continue;
                    }

                    // Re-enter through the generation/liveness checks before emitting a Ping. This
                    // prevents a lengthened interval from allowing an old timer to send early.
                    continue;
                }
            }

            await session.SendPingWithBackpressureAsync(ct).ConfigureAwait(false);
            lastPingTimestamp = timeProvider.GetTimestamp();
            previousIdleId = connection.PendingCalls.TrimIdlePageReserve(previousIdleId);
            sendImmediately = false;
        }
    }

    private void DispatchRpc(
        ClientConnection connection,
        long requestId,
        ProtocolV2FrameFlags flags,
        ref ReadOnlySequence<byte> payload)
    {
        var isError = (flags & ProtocolV2FrameFlags.Error) != 0;

        if (isError)
        {
            if (ProtocolV2PayloadCodec.TryPeekErrorCode(payload, out var peekedCode) &&
                peekedCode == SharpLinkErrorCode.Unavailable)
            {
                if (connection.PendingCalls.DispatchWireUnavailable(
                        requestId, payload, flags, _protocolOptions.MaxErrorMessageBytes))
                    return;
            }
            else
            {
                var error = ProtocolV2PayloadCodec.ReadError(payload, flags, _protocolOptions.MaxErrorMessageBytes);
                if (connection.PendingCalls.DispatchWireError(requestId, in error))
                    return;
            }
        }
        else
        {
            if (connection.PendingCalls.Dispatch(requestId, ref payload))
                return;
        }

        RecordLateResponse(connection, requestId);
    }

    private void RecordLateResponse(ClientConnection connection, long requestId)
    {
        SharpLinkTelemetry.RecordLateResponseDropped("client");
        if (!connection.ShouldLogLateResponse(out var suppressedCount))
            return;

        using var requestScope = BeginRequestLogScope(_logger, requestId);
        LogUnknownOrTimedOutResponse(_logger, suppressedCount);
    }

    private static long ReadMonotonicTimestamp(ReadOnlySequence<byte> payload)
    {
        var reader = new SequenceReader<byte>(payload);
        if (!reader.TryReadLittleEndian(out long timestamp))
            throw CreateProtocolViolationException("Heartbeat timestamp is truncated.");
        return timestamp;
    }
}
