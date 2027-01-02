namespace SharpLink.Client;

internal sealed partial class SharpLinkClient
{

    private static ValueTask DispatchStreamChunkAsync(RpcSession session, long requestId, ReadOnlySequence<byte> payload)
    {
        var reader = new SequenceReader<byte>(payload);
        if (!reader.TryReadLittleEndian(out short streamIdBits))
            throw CreateProtocolViolationException("StreamData stream ID is truncated.");
        var streamId = unchecked((ushort)streamIdBits);
        var streamPayload = payload.Slice(sizeof(ushort));
        return session.StreamManager.DispatchChunkAsync(requestId, streamId, streamPayload);
    }

    private void DispatchStreamComplete(
        ClientConnection connection,
        long requestId,
        ProtocolV2FrameFlags flags,
        ReadOnlySequence<byte> payload,
        SharpLinkProtocolOptions limits)
    {
        var streamId = TryReadStreamId(ref payload);
        SharpLinkMetadata? trailers = null;
        if ((flags & ProtocolV2FrameFlags.HasMetadata) != 0)
        {
            if (streamId != 0)
                throw CreateProtocolViolationException("Response trailers require the output stream.");
            trailers = ProtocolV3FrameParser.ReadOptionalMetadata(ref payload, flags, limits.MaxMetadataBytes);
        }
        if ((flags & ProtocolV2FrameFlags.Error) == 0)
        {
            if (streamId == 0)
            {
                connection.PendingCalls.TryComplete(
                    requestId,
                    PendingCallCompletionReason.RemoteStreamComplete, trailers: trailers);
            }
            else
                connection.Session.StreamManager.CompleteStream(requestId, streamId, exception: null);
            return;
        }
        var error = ProtocolV2PayloadCodec.ReadError(payload, flags, limits.MaxErrorMessageBytes);
        var exception = SharpLinkResourceExhaustion.CreateRemote(
            error.Code,
            error.DetailCode,
            error.Message);
        if (streamId == 0)
        {
            connection.PendingCalls.TryComplete(
                requestId,
                PendingCallCompletionReason.RemoteStreamComplete,
                exception, trailers);
        }
        else
            connection.Session.StreamManager.CompleteStream(requestId, streamId, exception);
    }

    private static ushort TryReadStreamId(ref ReadOnlySequence<byte> payload)
    {
        var firstSpan = payload.FirstSpan;
        ushort streamId;
        if (firstSpan.Length >= sizeof(ushort))
        {
            streamId = BinaryPrimitives.ReadUInt16LittleEndian(firstSpan);
        }
        else
        {
            var reader = new SequenceReader<byte>(payload);
            if (!reader.TryReadLittleEndian(out short streamIdBits))
                throw CreateProtocolViolationException("StreamComplete stream ID is truncated.");
            streamId = unchecked((ushort)streamIdBits);
        }

        payload = payload.Slice(sizeof(ushort));
        return streamId;
    }

    private void HandleDisconnected(ClientConnection connection, Exception ex)
    {
        connection.ObserveFatalFailureForAdmission();
        if (_cluster is not null)
        {
            _cluster.HandleConnectionFailure(connection, ex);
            return;
        }

        if (!TryStartConnectionCleanup(connection, "DisconnectedConnectionCleanup", ex))
            return;

        var session = connection.Session;
        using var sessionScope = BeginSessionLogScope(_logger, session.Id);
        LogClientDisconnectedWithError(_logger, ex);

        if (session.ReverseTransport is not null)
        {
            // A listener peer owns one physical session. Only its forward owner
            // can establish another session and issue a new peer handle.
            TransitionTo(ClientDialPhase.Draining);
            return;
        }

        if (ReadyConnectionCount != 0)
        {
            TransitionTo(ClientDialPhase.Ready);
            EnsureReconnectLoop();
            return;
        }

        SharpLinkReconnectPolicy reconnectPolicy;
        long readyTimestamp;
        bool hasReadyTimestamp;
        lock (_stateGate)
        {
            reconnectPolicy = CaptureReconnectPolicy().Policy;
            readyTimestamp = _readyTimestamp;
            hasReadyTimestamp = _hasReconnectReadyTimestamp;
            _readyTimestamp = default;
            _hasReconnectReadyTimestamp = false;
        }
        if (HasReachedReconnectStableWindow(readyTimestamp, hasReadyTimestamp, reconnectPolicy))
            Volatile.Write(ref _reconnectDelayTicks, reconnectPolicy.InitialDelay.Ticks);
        EnsureReconnectLoop(publishRecoveryState: true);
    }

    internal void HandleConnectionFatalFailure(ClientConnection connection, Exception exception)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(exception);
        HandleDisconnected(connection, exception);
    }

    private void EnsureReconnectLoop(bool publishRecoveryState = false)
    {
        lock (_stateGate)
        {
            if (_shutdownCts.IsCancellationRequested || Volatile.Read(ref _stopStarted) != 0)
                return;
            if (publishRecoveryState && ReadyConnectionCount == 0)
                TransitionTo(ClientDialPhase.Reconnecting);
            // Cluster clients and healthy fixed pools never need this semaphore.
            var signal = _reconnectSignal ??= new SemaphoreSlim(0, 1);
            if (_reconnectTask is not { IsCompleted: false })
            {
                _reconnectTask = ReconnectLoopAsync(signal);
                TrackFrameworkTask(_reconnectTask, "ReconnectLoop");
            }
            if (signal.CurrentCount == 0)
                signal.Release();
        }
    }

    private async Task ReconnectLoopAsync(SemaphoreSlim signal)
    {
        // Stop closes admission before it cancels the shutdown token. A
        // graceful drain can keep that interval open for the entire grace
        // period. Missing Ready slots in that interval are not dial demand.
        while (Volatile.Read(ref _stopStarted) == 0)
        {
            try
            {
                await signal.WaitAsync(_shutdownCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_shutdownCts.IsCancellationRequested)
            {
                return;
            }

            // A disconnect or a resize can request recovery while an initial batch still owns
            // the missing slots. Recheck demand once the batch has published or rolled back.
            if (PendingInitialBatch is { } initial)
                await initial.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

            while (ReadyConnectionCount < _connectionPoolOptions.MinConnections &&
                   Volatile.Read(ref _stopStarted) == 0)
            {
                var generation = CaptureReconnectPolicy();
                var baseDelay = ResolveReconnectDelay(Volatile.Read(ref _reconnectDelayTicks), generation.Policy);
                var origin = BeginCredentialAttempt();
                try
                {
                    if (!await WaitForReconnectDelayAsync(baseDelay, generation, _shutdownCts.Token).ConfigureAwait(false))
                        continue;
                    if (Volatile.Read(ref _stopStarted) != 0)
                        return;
                    SharpLinkTelemetry.ReconnectAttempt();
                    await ConnectOneAsync(_shutdownCts.Token, origin).ConfigureAwait(false);
                    if (Volatile.Read(ref _stopStarted) != 0)
                        return;
                    PublishReadyState();
                    var completionPolicy = generation.Policy;
                    if (IsCurrentReconnectPolicyGeneration(generation))
                    {
                        Volatile.Write(
                            ref _reconnectDelayTicks,
                            ResolveReconnectCompletionDelay(baseDelay, reconnected: true, completionPolicy).Ticks);
                    }
                }
                catch (OperationCanceledException) when (_shutdownCts.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    if (Volatile.Read(ref _stopStarted) != 0)
                        return;
                    using var scope = BeginSessionLogScope(_logger, "reconnect");
                    LogDialFailure(_logger, nameof(ReconnectLoopAsync), ex, origin);
                    var completionPolicy = generation.Policy;
                    if (IsCurrentReconnectPolicyGeneration(generation))
                    {
                        Volatile.Write(
                            ref _reconnectDelayTicks,
                            ResolveReconnectCompletionDelay(baseDelay, reconnected: false, completionPolicy).Ticks);
                    }
                    TransitionTo(ClientDialPhase.Reconnecting);
                }
            }
        }
    }

    private bool RemoveReadyConnection(ClientConnection connection, bool retainForStop = false)
    {
        lock (_poolGate)
        {
            // Stop closes admission before it can acquire the assembly registry
            // and pool gates. Initial dials can already fail in that interval.
            if ((retainForStop && Volatile.Read(ref _stopStarted) != 0) || !_connections.Remove(connection))
                return false;
            PublishReadySnapshotLocked();
            return true;
        }
    }

    private bool TryStartConnectionCleanup(
        ClientConnection connection,
        string operation,
        Exception? failure = null)
    {
        lock (_poolGate)
        {
            // Orderly retirement also yields to the original stop budget.
            // A transport failure can still release waiters until the pool seals.
            if (_poolStopping || (failure is null && Volatile.Read(ref _stopStarted) != 0) ||
                !_connections.Remove(connection))
                return false;

            PublishReadySnapshotLocked();
            QueueConnectionCleanup(connection, operation, failure);
            return true;
        }
    }

    // Call while owning the topology gate that detaches the connection. Register before stop
    // can seal supervision, but never execute Fail/Dispose synchronously under that gate:
    // pending completion can wait for registration, which may need the same topology gate.
    private void QueueConnectionCleanup(ClientConnection connection, string operation, Exception? failure = null)
    {
        var retirement = failure is null && connection.State == ClientConnectionState.Draining
            ? connection.Session.PeerTransport : null;
        if (retirement is not null)
            Interlocked.Increment(ref _retiringPeers);
        TrackFrameworkTask(Task.Run(async () =>
        {
            Exception? completionFailure = null;
            try
            {
                if (failure is not null)
                    connection.Fail(failure);
                else if (retirement is not null)
                    await retirement.RetireAsync(_shutdownCts.Token).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                completionFailure = exception;
            }
            finally
            {
                if (retirement is not null)
                    Interlocked.Decrement(ref _retiringPeers);
            }
            try { await DisposeDisconnectedConnectionAsync(connection).ConfigureAwait(false); }
            catch (Exception exception)
            {
                if (completionFailure is not null)
                    throw new AggregateException(completionFailure, exception);
                throw;
            }
            if (completionFailure is not null)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(completionFailure).Throw();
        }), operation);
    }

    private void MarkConnectionDraining(ClientConnection connection)
    {
        // Record peer shutdown even when local retirement has already won.
        connection.Session.ObserveVersionGoAway();
        if (connection.Session.ReverseTransport is { } reverse)
        {
            // Seal cached proxies before publishing the signal. Keep the pinned
            // connection in the owner snapshot so the asynchronous listener
            // drain can join admitted calls and flush while this reader runs.
            connection.MarkDraining();
            reverse.NotifyGoAway();
            return;
        }
        // A locally retired dialer is already Draining. Signal the return GoAway
        // before the state check so its cleanup can complete in that case too.
        connection.Session.PeerTransport?.NotifyGoAway();
        if (!connection.MarkDraining())
            return;
        ReportGoAwayToCircuitBreaker(connection);
        if (_cluster is not null)
        {
            _cluster.MarkConnectionDraining(connection);
            return;
        }
        lock (_poolGate)
            PublishReadySnapshotLocked();

        RetireDrainingConnectionIfIdle(connection);

        // The peer is draining this connection, not stopping the client.
        EnsureReconnectLoop(publishRecoveryState: true);
    }

    private void ReportGoAwayToCircuitBreaker(ClientConnection connection)
    {
        if (_endpointAdmissionPolicy is not SharpLinkCircuitBreaker breaker)
            return;

        if (_cluster?.TryGetEndpointCandidate(connection, out var clusterEndpoint) == true)
        {
            breaker.ReportInfrastructureFailure(clusterEndpoint);
            return;
        }

        if (_fixedEndpoint is { } fixedEndpoint)
        {
            var endpoint = new SharpLinkEndpointCandidate(
                fixedEndpoint,
                ReadyConnectionCount,
                ActiveClientCallCount,
                generation: 0);
            breaker.ReportInfrastructureFailure(endpoint);
        }
    }

    internal void RetireDrainingConnectionIfIdle(ClientConnection connection)
    {
        if (_cluster is not null)
        {
            _cluster.RetireDrainingConnectionIfIdle(connection);
            return;
        }
        if (connection.State != ClientConnectionState.Draining ||
            connection.ActiveCallCount != 0 ||
            // The physical listener still owns the forward direction. Its GoAway
            // fence must finish before the reverse client can retire this transport.
            connection.Session.TransportRole == PeerTransportRole.Listener ||
            !TryStartConnectionCleanup(connection, "DrainingConnectionCleanup"))
        {
            return;
        }
    }

    private void EnsureExpansion()
    {
        if (ReadyConnectionCount >= _connectionPoolOptions.MaxConnections)
            return;

        lock (_stateGate)
        {
            if (_shutdownCts.IsCancellationRequested ||
                ReadyConnectionCount >= _connectionPoolOptions.MaxConnections ||
                PendingInitialBatch is not null ||
                _expansionTask is { IsCompleted: false })
            {
                return;
            }
            _expansionTask = ExpandOneAsync();
            TrackFrameworkTask(_expansionTask, "ConnectionPoolExpansion");
        }
    }

    private async Task ExpandOneAsync()
    {
        var origin = BeginCredentialAttempt();
        try
        {
            if (ReadyConnectionCount >= _connectionPoolOptions.MaxConnections)
                return;
            await ConnectOneAsync(_shutdownCts.Token, origin).ConfigureAwait(false);
            PublishReadyState();
        }
        catch (OperationCanceledException) when (_shutdownCts.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            using var scope = BeginSessionLogScope(_logger, "pool-expand");
            LogDialFailure(_logger, nameof(ExpandOneAsync), ex, origin);
            if (!_shutdownCts.IsCancellationRequested &&
                ReadyConnectionCount < _connectionPoolOptions.MinConnections)
            {
                TransitionTo(ClientDialPhase.Reconnecting);
                EnsureReconnectLoop();
            }
        }
    }

    private static async Task DisposeDisconnectedConnectionAsync(ClientConnection connection)
    {
        try
        {
            await connection.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is ObjectDisposedException or IOException or SocketException)
        {
        }
    }
}
