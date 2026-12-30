namespace SharpLink.Runtime;

/// <summary>Owns protocol state, buffering, flow control, and lifecycle for one RPC transport connection.</summary>
internal sealed partial class RpcSession
{
    internal string Id { get; }
    /// <summary>Gets the instance-owned runtime services used by this session.</summary>
    internal SharpLinkRuntimeContext RuntimeContext { get; }
    internal RpcSessionRole Role { get; }
    private RpcSessionProtocolState _protocolState = RpcSessionProtocolState.Handshaking;
    private int _handshakeCompletionStarted;
    internal NegotiatedSessionOptions? NegotiatedOptions
        => Volatile.Read(ref _protocolState).Options;
    internal ProtocolV2Capabilities NegotiatedCapabilities
        => Volatile.Read(ref _protocolState).Options?.Capabilities ?? ProtocolV2Capabilities.None;
    internal int NegotiatedMaxFramePayloadBytes
        => Volatile.Read(ref _protocolState).Options?.MaxFramePayloadBytes ??
            RuntimeContext.Protocol.MaxFramePayloadBytes;
    internal RpcSessionProtocolPhase ProtocolPhase
        => Volatile.Read(ref _protocolState).Phase;
    internal bool HasStreamFlowControl
        => Volatile.Read(ref _protocolState).FlowController is not null;
    private long _lastActiveTimestamp;
    private long _lastActiveUtcTicks;
    internal DateTime LastActive
    {
        get => new(Volatile.Read(ref _lastActiveUtcTicks), DateTimeKind.Utc);
        set
        {
            Volatile.Write(
                ref _lastActiveUtcTicks,
                value.Kind == DateTimeKind.Local
                    ? value.ToUniversalTime().Ticks
                    : value.Ticks);
        }
    }
    internal TimeSpan TimeSinceLastActivity
        => RuntimeContext.TimeProvider.GetElapsedTime(Volatile.Read(ref _lastActiveTimestamp));
    internal PipeReader Input => _transport.Input;
    private PipeWriter Output => _transport.Output;

    private readonly CancellationTokenSource _cts = new();
    private readonly CancellationToken _lifetimeToken;
    private readonly ITransportConnection _transport;
    internal EndPoint? LocalEndPoint => _transport.LocalEndPoint;
    internal EndPoint? RemoteEndPoint => _transport.RemoteEndPoint;
    internal bool IsPlainTcp => _transport is StreamTransportConnection { IsPlainTcp: true };
    private SessionTerminal? _terminal;
    private int _cleanupStarted;
    private int _stopped;
    private readonly TaskCompletionSource<bool> _stoppedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Lock _ctsGate = new();
    private bool _ctsCancellationSignaled;
    private readonly Lock _transportDisposeGate = new();
    private Task? _transportDisposeTask;

    internal StreamManager StreamManager { get; }
    internal bool IsConnected => Volatile.Read(ref _terminal) is null;
    internal CancellationToken LifetimeToken => _lifetimeToken;

    private readonly Lock _pumpGate = new();
    private readonly RpcSessionFlushOptions? _flushOptions;
    private SendPump? _pump;
    private readonly string _telemetrySide;
    private int _telemetryConnectionState;
    private const int TelemetryNotOpened = 0;
    private const int TelemetryOpened = 1;
    private const int TelemetryClosed = 2;

    internal void MarkActive()
    {
        var timeProvider = RuntimeContext.TimeProvider;
        Volatile.Write(ref _lastActiveTimestamp, timeProvider.GetTimestamp());
        Volatile.Write(ref _lastActiveUtcTicks, timeProvider.GetUtcNow().UtcDateTime.Ticks);
    }

    /// <summary>Creates an RPC session that owns one transport connection.</summary>
    /// <param name="connection">The independently owned transport connection.</param>
    /// <param name="creationOptions">The complete immutable session configuration.</param>
    internal RpcSession(ITransportConnection connection, RpcSessionCreationOptions creationOptions)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(creationOptions);
        ArgumentException.ThrowIfNullOrWhiteSpace(connection.Id);
        ArgumentNullException.ThrowIfNull(connection.Input);
        ArgumentNullException.ThrowIfNull(connection.Output);

        _transport = connection;
        _lifetimeToken = _cts.Token;
        Id = connection.Id;
        Role = creationOptions.Role;
        RuntimeContext = creationOptions.RuntimeContext;
        _compressionSendPolicyState = creationOptions.CompressionSendPolicyState;
        _lastActiveTimestamp = RuntimeContext.TimeProvider.GetTimestamp();
        _lastActiveUtcTicks = RuntimeContext.TimeProvider.GetUtcNow().UtcDateTime.Ticks;
        StreamManager = new StreamManager(
            creationOptions.RuntimeContext.Concurrency,
            AcceptReceivedStreamBytes,
            OnStreamBytesConsumed,
            OnReceiveStreamCompleted,
            creationOptions.RuntimeContext.Protocol.MaxConcurrentStreamsPerConnection,
            Fault);
        _flushOptions = creationOptions.FlushOptions;
        _telemetrySide = creationOptions.TelemetrySide;
    }

    internal IRpcByteBufferWriter RentFrameWriter()
        => RuntimeContext.Buffers.Rent(checked(ProtocolV3Constants.HeaderBytes + NegotiatedMaxFramePayloadBytes));

    private IRpcByteBufferWriter RentSizedStreamItemFrameWriter(int encodedBytes)
    {
        var maxPayload = NegotiatedMaxFramePayloadBytes;
        var maxWritten = checked(ProtocolV3Constants.HeaderBytes + maxPayload + 4);
        // Leave invalid codec predictions on the original validation/error path.
        return (uint)encodedBytes <= maxPayload - sizeof(ushort)
            ? RuntimeContext.Buffers.RentForKnownFrame(maxWritten,
                ProtocolV3Constants.HeaderBytes + sizeof(ushort) + encodedBytes + 4)
            : RuntimeContext.Buffers.Rent(maxWritten);
    }

    internal ValueTask AcquireStreamSendCreditAsync(
        long requestId,
        ushort streamId,
        int encodedBytes,
        CancellationToken cancellationToken,
        bool allowSizedCreditSlot = false,
        IGeneratedOutputStop? outputStop = null)
    {
        var controller = Volatile.Read(ref _protocolState).FlowController;
        return controller is null
            ? ValueTask.CompletedTask
            : controller.AcquireSendCreditAsync(requestId, streamId, encodedBytes, cancellationToken,
                allowSizedCreditSlot, null, outputStop);
    }

    internal void ReturnUnsentStreamCredit(long requestId, ushort streamId, int encodedBytes)
        => Volatile.Read(ref _protocolState).FlowController?.ReturnUnsentCredit(requestId, streamId, encodedBytes);

    internal void ApplyWindowUpdate(long requestId, in ProtocolV2WindowUpdate update)
    {
        var controller = Volatile.Read(ref _protocolState).FlowController ??
            throw new SharpLinkProtocolViolationException(
                ProtocolViolationReason.ProtocolState,
                "WindowUpdate was received without negotiated flow control.");
        controller.ApplyWindowUpdate(requestId, update.StreamId, checked((int)update.Credit));
    }

    internal void CompleteSendStream(long requestId, ushort streamId, Exception? exception = null)
        => Volatile.Read(ref _protocolState).FlowController?.CompleteSendStream(requestId, streamId, exception);

    internal void AbortSendStreams(long requestId, Exception exception)
        => Volatile.Read(ref _protocolState).FlowController?.AbortSendStreams(requestId, exception);

    internal void AbortSendStreams(long requestId, ProtocolV2CancelReason cancelReason)
    {
        Volatile.Read(ref _protocolState).FlowController?.AbortSendStreams(requestId, cancelReason);
        Volatile.Read(ref _preCreditSerializedBudget)?.AbortRequest(requestId, cancelReason);
    }

    private void AcceptReceivedStreamBytes(long requestId, ushort streamId, int encodedBytes)
        => Volatile.Read(ref _protocolState).FlowController?.AcceptReceived(requestId, streamId, encodedBytes);

    internal void RefundDiscardedStreamData(long requestId, ushort streamId, int encodedBytes)
    {
        if (Volatile.Read(ref _protocolState).FlowController is not { } controller)
            return;
        controller.ValidateDiscardedReceive(requestId, streamId, encodedBytes);
        TrySendWindowUpdate(requestId, streamId, encodedBytes);
    }

    private void OnStreamBytesConsumed(long requestId, ushort streamId, int encodedBytes)
    {
        var controller = Volatile.Read(ref _protocolState).FlowController;
        var credit = controller?.RecordConsumed(requestId, streamId, encodedBytes) ?? 0;
        if (credit != 0)
            TrySendWindowUpdate(requestId, streamId, credit);
        DrainConsumedCreditUpdates(controller);
    }

    private void OnReceiveStreamCompleted(long requestId, ushort streamId)
    {
        var controller = Volatile.Read(ref _protocolState).FlowController;
        var credit = controller?.FlushConsumed(requestId, streamId) ?? 0;
        if (credit != 0)
            TrySendWindowUpdate(requestId, streamId, credit);
        DrainConsumedCreditUpdates(controller);
    }

    private void DrainConsumedCreditUpdates(StreamFlowController? controller)
    {
        if (controller is null)
            return;
        while (controller.TryTakeConsumedCreditUpdate(out var requestId, out var streamId, out var credit))
            TrySendWindowUpdate(requestId, streamId, credit);
    }

    private void TrySendWindowUpdate(long requestId, ushort streamId, int credit)
    {
        try
        {
            this.SendWindowUpdate(requestId, streamId, credit);
        }
        catch (SharpLinkException exception) when (
            exception.Code is SharpLinkErrorCode.ConnectionClosed or SharpLinkErrorCode.ResourceExhausted)
        {
            Fault(exception);
        }
    }

    internal ValueTask SendPacketAndFlushAsync(
        IRpcByteBufferWriter packet,
        CancellationToken ct = default)
        => SendPacketAsync(packet, waitForCapacity: true, forceFlush: true, ct);

    internal ValueTask FlushSendQueueAsync(CancellationToken ct = default)
    {
        try { return SendPacketAsync(RuntimeContext.Buffers.Rent(), waitForCapacity: true, forceFlush: true, ct, allowEmpty: true); }
        catch (Exception exception) { return ValueTask.FromException(exception); }
    }

    internal ValueTask SendPacketAsync(
        IRpcByteBufferWriter packet,
        bool waitForCapacity,
        bool forceFlush,
        CancellationToken ct = default,
        bool allowEmpty = false)
    {
        PooledFlushCompletion? flushCompletion = null;
        try
        {
            packet = PrepareOutboundFrame(packet, ct, allowEmpty);
            var pump = GetOrCreatePumpOrReturn(packet);
            if (forceFlush)
                flushCompletion = RentFlushCompletion();
            var frame = CreateFrameOrReturn(packet, forceFlush, null, directCompletion: flushCompletion);

            SendEnqueueResult result;
            if (waitForCapacity)
            {
                var enqueueTask = pump.EnqueueAsync(frame, ct);
                if (!enqueueTask.IsCompletedSuccessfully)
                    return AwaitSendPacketAfterEnqueueAsync(enqueueTask, flushCompletion, ct);
                result = enqueueTask.Result;
            }
            else
            {
                result = pump.TryEnqueue(frame);
            }

            if (result != SendEnqueueResult.Accepted)
            {
                flushCompletion?.AbandonUnaccepted();
                return ValueTask.FromException(CreateSendEnqueueFailure(result));
            }

            return flushCompletion is not null
                ? flushCompletion.WaitAsync(ct)
                : ValueTask.CompletedTask;
        }
        catch (Exception exception)
        {
            flushCompletion?.AbandonUnaccepted();
            return ValueTask.FromException(exception);
        }
    }

    internal ValueTask SendPacketWithBackpressureAsync(
        IRpcByteBufferWriter packet,
        CancellationToken cancellationToken = default,
        long responseRequestId = 0)
    {
        try
        {
            packet = PrepareOutboundFrame(packet, cancellationToken);
            var frame = CreateFrameOrReturn(packet, forceFlush: false, flushCompletion: null);
            var pump = GetOrCreatePumpOrReturn(packet);
            var result = pump.TryEnqueueForBackpressure(frame);
            if (result == SendEnqueueResult.Accepted)
                return ValueTask.CompletedTask;
            if (result == SendEnqueueResult.Closed)
                throw GetTerminalException();
            return AwaitBackpressureEnqueueAsync(pump, frame, cancellationToken, responseRequestId);
        }
        catch (Exception exception)
        {
            return ValueTask.FromException(exception);
        }
    }

    private async ValueTask AwaitBackpressureEnqueueAsync(
        SendPump pump,
        OwnedFrame frame,
        CancellationToken cancellationToken,
        long responseRequestId)
    {
        var result = await pump.EnqueueAsync(frame, cancellationToken).ConfigureAwait(false);
        if (result == SendEnqueueResult.Accepted)
            return;
        if (result != SendEnqueueResult.Full || responseRequestId == 0 || Role != RpcSessionRole.Server)
            throw CreateSendEnqueueFailure(result);

        // Only an impossible reservation returns Full from the waiting path.
        // The original writer is already released. The server has claimed the
        // call, so a local exception alone would leave the peer waiting forever.
        try
        {
            await this.SendQueueCapacityErrorAsync(responseRequestId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            Fault(error);
            throw;
        }
    }

    /// <summary>
    /// Captures pending capacity-waiting send producers for a cold maintenance boundary.
    /// The caller must first seal ingress and physically drain every other producer,
    /// including control and terminal callbacks. This does not seal future sends,
    /// wait for transport flush, or replace a subsequent normal-FIFO fence.
    /// </summary>
    internal Task CaptureBackpressuredSendDrain()
        => Volatile.Read(ref _pump)?.CaptureBackpressuredSendDrain() ?? Task.CompletedTask;

    // The writer is still ours until the pump receives the frame. Custom writers
    // can fail while exposing either the header or the memory used by the pump.
    private OwnedFrame CreateFrameOrReturn(
        IRpcByteBufferWriter packet,
        bool forceFlush,
        TaskCompletionSource<bool>? flushCompletion,
        IRequestEmissionFailureObserver? failureObserver = null,
        InputHeadEmission? inputHead = null,
        IFrameFlushCompletion? directCompletion = null)
    {
        try
        {
            var header = packet.WrittenSpan;
            var priority = GetFramePriority(header);
            // Capture the type before any custom writer property can invalidate the header.
            var type = header.IsEmpty ? default : (ProtocolV2FrameType)header[1];
            var frame = directCompletion is not null
                ? OwnedFrame.WithDirectCompletion(packet, forceFlush, directCompletion, priority)
                : failureObserver is not null && flushCompletion is null && inputHead is null
                    ? OwnedFrame.WithFailureObserver(packet, forceFlush, failureObserver, priority, header)
                    : new OwnedFrame(packet, forceFlush, flushCompletion, priority, inputHead);
            return frame.WithOrdering(type);
        }
        catch (Exception failure)
        {
            ReturnUnpublishedFrame(packet, failure);
            throw;
        }
    }

    internal void ReturnUnpublishedFrame(IRpcByteBufferWriter packet, Exception failure)
    {
        try { RuntimeContext.Buffers.Return(packet); }
        catch (Exception cleanup) { throw new AggregateException(failure, cleanup); }
    }

    private static void ObserveAbandonedFlushCompletion(Task flushCompletion)
        => _ = ObserveAbandonedFlushCompletionAsync(flushCompletion);

    private static async Task ObserveAbandonedFlushCompletionAsync(Task flushCompletion)
    {
        try
        {
            await flushCompletion.ConfigureAwait(false);
        }
        catch
        {
            // Observation only: the cancelled enqueuer already surfaced its own cancellation.
        }
    }

    private static RpcFramePriority GetFramePriority(ReadOnlySpan<byte> frame)
    {
        // A flush marker follows every physical lane, including queued stream tails.
        if (frame.IsEmpty)
            return RpcFramePriority.BulkStream;
        if (frame.Length < ProtocolV3Constants.HeaderBytes)
            throw new InvalidOperationException("Missing Protocol v3 frame header.");
        var type = (ProtocolV2FrameType)frame[1];
        // Dependency ordering overrides hints. Keep raw cancels behind their
        // requests. CreateFrameOrReturn pairs the control budget with an
        // explicit FIFO dependency when constructing a cancel with a receipt.
        return type switch
        {
            ProtocolV2FrameType.Cancel or ProtocolV2FrameType.Request => RpcFramePriority.Request,
            ProtocolV2FrameType.StreamData or ProtocolV2FrameType.StreamComplete => RpcFramePriority.BulkStream,
            _ => (RpcFramePriority)frame[3]
        };
    }

    private void ValidateOutboundPacket(IRpcByteBufferWriter packet, bool allowEmpty)
    {
        if (Volatile.Read(ref _terminal) is { } terminal)
            throw terminal.Exception;

        var length = packet.WrittenCount;
        if (length == 0)
        {
            if (allowEmpty)
                return;
            throw new InvalidOperationException("Only an internal flush marker may be empty.");
        }
        if (length < ProtocolV3Constants.HeaderBytes)
            throw new InvalidOperationException("Outbound frame is shorter than the protocol header.");

        var protocolState = Volatile.Read(ref _protocolState);
        if (protocolState.Phase is RpcSessionProtocolPhase.Stopping or RpcSessionProtocolPhase.Terminal &&
            Volatile.Read(ref _terminal) is { } phaseTerminal)
        {
            throw phaseTerminal.Exception;
        }
        var maxFramePayloadBytes = protocolState.Options?.MaxFramePayloadBytes ??
            RuntimeContext.Protocol.MaxFramePayloadBytes;
        var payloadLength = length - ProtocolV3Constants.HeaderBytes;
        if (payloadLength > maxFramePayloadBytes)
        {
            throw new SharpLinkException(
                SharpLinkErrorCode.ResourceExhausted,
                $"Outbound frame payload exceeds the negotiated {maxFramePayloadBytes}-byte limit.");
        }

        var span = packet.WrittenSpan;
        if (span[0] != ProtocolV3Constants.Magic)
            throw new InvalidOperationException("Outbound frame has an invalid protocol magic byte.");
        var type = (ProtocolV2FrameType)span[1];
        EnsureOutboundFrameAllowed(protocolState.Phase, type, packet);
        // Check cached peer proxies at request publication, after application serialization.
        // Existing streams, responses and shutdown frames must remain able to complete.
        if (_transport is ReversePeerTransport { RequestCredentialExpiresAt: { } expires } &&
            ContractBindingWire.IsRequestFrame(type) && expires <= RuntimeContext.TimeProvider.GetUtcNow())
            throw new SharpLinkException(SharpLinkErrorCode.AuthenticationExpired, "The peer identity expired.");
        var encodedPayloadLength = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(4, sizeof(int)));
        if (encodedPayloadLength != payloadLength)
            throw new InvalidOperationException("Outbound frame payload length does not match its header.");
    }

    internal long QueuedSendBytes => Volatile.Read(ref _pump)?.QueuedBytes ?? 0;
    internal bool HasPendingSendPumpIdleWait => Volatile.Read(ref _pump)?.HasPendingIdleWait ?? false;

    internal bool IsDraining => ProtocolPhase == RpcSessionProtocolPhase.Draining;

    internal bool CanAcceptCalls =>
        ProtocolPhase == RpcSessionProtocolPhase.Ready && IsConnected;

    /// <summary>
    /// Validates a stable Session lifecycle snapshot at a transition or test boundary.
    /// This intentionally does not run for every frame or request.
    /// </summary>
    internal void AssertStateInvariant()
    {
        var phase = ProtocolPhase;
        var acceptsCalls = CanAcceptCalls;
        if (phase == RpcSessionProtocolPhase.Ready && !acceptsCalls)
        {
            throw new InvalidOperationException(
                "A Ready RPC session must remain connected and accept new calls at a stable lifecycle boundary.");
        }
        if (acceptsCalls && phase is (
                RpcSessionProtocolPhase.Draining or
                RpcSessionProtocolPhase.Stopping or
                RpcSessionProtocolPhase.Terminal))
        {
            throw new InvalidOperationException(
                "A draining or terminal RPC session must not accept a new call at a stable lifecycle boundary.");
        }
        if (phase is RpcSessionProtocolPhase.Stopping or RpcSessionProtocolPhase.Terminal)
        {
            if (Volatile.Read(ref _terminal) is null)
            {
                throw new InvalidOperationException(
                    "A stopping or terminal RPC session must publish its terminal reason before the stable lifecycle boundary.");
            }
            if (!StreamManager.IsTerminated)
            {
                throw new InvalidOperationException(
                    "A stopping or terminal RPC session must publish receive-stream termination before the stable lifecycle boundary.");
            }
            if (Volatile.Read(ref _pump) is { } pump && !pump.IsStopRequested)
            {
                throw new InvalidOperationException(
                    "A stopping or terminal RPC session must request send-pump stop before the stable lifecycle boundary.");
            }
        }
    }

    internal event Action? OnConnected;
    internal void NotifyConnected()
    {
        if (Volatile.Read(ref _terminal) is not null ||
            Interlocked.CompareExchange(
                ref _telemetryConnectionState,
                TelemetryOpened,
                TelemetryNotOpened) != TelemetryNotOpened)
        {
            return;
        }

        SharpLinkTelemetry.ConnectionOpened(_telemetrySide);
        if (Volatile.Read(ref _terminal) is not null)
        {
            RecordTelemetryConnectionClosed();
            return;
        }
        OnConnected?.Invoke();
    }
    internal event Action<Exception?>? OnDisconnected;
    internal void NotifyDisconnected(Exception? exception = null)
        => Fault(exception ?? new SharpLinkException(SharpLinkErrorCode.ConnectionClosed, "Transport closed."));

    private void Fault(Exception exception)
    {
        var structured = exception as SharpLinkException ??
            new SharpLinkException(SharpLinkErrorCode.ConnectionClosed, "Transport closed.", exception);
        if (TryPublishFault(structured, SessionTerminalState.Faulted))
            CompletePublishedFault(structured);
    }

    private void CompletePublishedFault(SharpLinkException structured)
    {
        // Release capacity waiters before callbacks, without waking the pump
        // to flush already queued writes before its cancellation token is set.
        Volatile.Read(ref _pump)?.PulseCapacityWaiters();
        CompleteFault(structured);
    }

    private bool TryPublishFault(SharpLinkException exception, SessionTerminalState state)
        => Interlocked.CompareExchange(ref _terminal, new SessionTerminal(state, exception), null) is null;

    private void CompleteFault(SharpLinkException structured)
    {
        TransitionProtocolPhaseToTerminal();
        RecordTelemetryConnectionClosed();
        try { CancelSession(); }
        finally
        {
            // Cancel invokes external callbacks. Their failure must not strand
            // receive routes, a stopped transport or pending-call observers.
            Volatile.Read(ref _protocolState).FlowController?.Complete(structured);
            CapturePumpForStop()?.Stop();
            CompleteReceiveStreams(structured);
            ObserveTransportDispose(StartTransportDispose());
            try
            {
                OnDisconnected?.Invoke(structured);
            }
            catch
            {
            }
        }
    }

    internal async ValueTask DisposeAsync()
    {
        BeginShutdown();

        if (Interlocked.CompareExchange(ref _cleanupStarted, 1, 0) != 0)
        {
            await _stoppedTcs.Task.ConfigureAwait(false);
            return;
        }

        Exception? cleanupException = null;
        try
        {
            try
            {
                CancelSession();
            }
            catch (Exception exception)
            {
                cleanupException = exception;
            }

            var pump = CapturePumpForStop();
            try
            {
                pump?.Stop();
                InterruptCanceledPipeWrite();
                if (pump is not null)
                    await pump.WaitForStopAsync().ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                cleanupException = CombineCleanupExceptions(cleanupException, exception);
            }

            try
            {
                await StartTransportDispose().ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                cleanupException = CombineCleanupExceptions(cleanupException, exception);
            }
        }
        finally
        {
            TransitionProtocolPhaseToTerminal();
            CloseSchemaBindings();
            DisposeSessionCancellation();
            ClearFlushCompletionPool();
            if (cleanupException is null)
                _stoppedTcs.TrySetResult(true);
            else
                _stoppedTcs.TrySetException(cleanupException);
        }

        if (cleanupException is not null)
        {
            // A single-owner dispose has no other observer for the faulted TCS task: the
            // rethrow below surfaces only a copy to the caller, so observe the task here
            // to keep the fault off the finalizer (issue #216).
            _ = _stoppedTcs.Task.Exception;
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(cleanupException).Throw();
        }
    }

    internal void BeginShutdown()
    {
        var stopping = new SessionTerminal(
            SessionTerminalState.Stopping,
            new SharpLinkException(SharpLinkErrorCode.ConnectionClosed, "Session is stopping."));
        var existing = Interlocked.CompareExchange(ref _terminal, stopping, null);
        var terminal = existing ?? stopping;
        if (existing is null)
        {
            // Callbacks can release capacity or join waiting sends. Stop the
            // published pump first, but only join an in-flight constructor
            // after notification: its Output getter may be waiting for it.
            Volatile.Read(ref _pump)?.Stop();
            RecordTelemetryConnectionClosed();
        }

        TransitionProtocolPhaseToStopping();

        // These registrations can race the terminal transition during handshake. Repeat the
        // idempotent signal on every caller so a late publication cannot keep shutdown joined.
        Volatile.Read(ref _protocolState).FlowController?.Complete(terminal.Exception);
        CompleteReceiveStreams(terminal.Exception);
        if (existing is null)
        {
            try
            {
                OnDisconnected?.Invoke(terminal.Exception);
            }
            catch
            {
            }
        }
        CapturePumpForStop()?.Stop();
    }

    private void CancelSession()
    {
        lock (_ctsGate)
        {
            if (_ctsCancellationSignaled)
                return;

            // Publish ownership before callbacks run so cancellation cannot re-enter this path.
            _ctsCancellationSignaled = true;
            _cts.Cancel();
        }
    }

    private void DisposeSessionCancellation()
    {
        lock (_ctsGate)
        {
            _cts.Dispose();
            Volatile.Write(ref _stopped, 1);
        }
    }

    private static Exception CombineCleanupExceptions(Exception? first, Exception next)
        => first is null ? next : new AggregateException(first, next);

    private void CompleteReceiveStreams(Exception exception)
    {
        try
        {
            StreamManager.CompleteAll(exception);
        }
        catch
        {
            // A user dispatcher cleanup failure cannot interrupt terminal transport cleanup.
        }
    }

    private void RecordTelemetryConnectionClosed()
    {
        if (Interlocked.Exchange(ref _telemetryConnectionState, TelemetryClosed) == TelemetryOpened)
            SharpLinkTelemetry.ConnectionClosed(_telemetrySide);
    }

    private Exception GetTerminalException()
        => Volatile.Read(ref _terminal)?.Exception ??
           new SharpLinkException(SharpLinkErrorCode.ConnectionClosed, "Session is closed.");

    // A read loop cancelled by a pump fault can report a generic disconnect before the
    // OnDisconnected callback runs. Pending completion must retain the already-published cause.
    internal Exception? PublishedFailure
        => Volatile.Read(ref _terminal) is { State: SessionTerminalState.Faulted or SessionTerminalState.QuiescentPumpFault } terminal
            ? terminal.Exception
            : null;

    private void ReturnBuffer(IRpcByteBufferWriter writer)
        => RuntimeContext.Buffers.Return(writer);

    private Task StartTransportDispose()
    {
        lock (_transportDisposeGate)
        {
            if (_transportDisposeTask is not null)
                return _transportDisposeTask;

            try
            {
                var terminal = Volatile.Read(ref _terminal);
                _transportDisposeTask = terminal is { State: SessionTerminalState.QuiescentPumpFault } &&
                    _transport is IQuiescentPumpFaultDisposal faultedOutput
                    ? faultedOutput.DisposeAfterPumpFaultAsync(terminal.Exception).AsTask()
                    : _transport.DisposeAsync().AsTask();
            }
            catch (Exception ex)
            {
                _transportDisposeTask = Task.FromException(ex);
            }

            return _transportDisposeTask;
        }
    }

    private static void ObserveTransportDispose(Task disposeTask)
    {
        if (!disposeTask.IsCompletedSuccessfully)
            _ = ObserveTransportDisposeAsync(disposeTask);
    }

    private static async Task ObserveTransportDisposeAsync(Task disposeTask)
    {
        try
        {
            await disposeTask.ConfigureAwait(false);
        }
        catch
        {
            // DisposeAsync awaits the same single-flight task and preserves this failure for the owner.
        }
    }

    private sealed record SessionTerminal(SessionTerminalState State, SharpLinkException Exception);

    private enum SessionTerminalState
    {
        Faulted,
        QuiescentPumpFault,
        Stopping
    }

    internal enum SendEnqueueResult
    {
        Accepted,
        Full,
        Closed
    }
}
