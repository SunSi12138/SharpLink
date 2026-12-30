namespace SharpLink.Client;

internal enum ClientConnectionState : byte
{
    Ready,
    Draining,
    Closed
}

/// <summary>Owns all mutable call state associated with one physical RPC session.</summary>
internal sealed partial class ClientConnection :
    IUnaryWireErrorPassthrough,
    IRpcClientStreamSink,
    IStreamConsumerDeliveryGate,
    IAsyncDisposable
{
    // Only fatal publication and planned replacement take this gate. Ordinary RPC admission
    // remains lock-free and observes the shared redirect publication that performs the cut.
    // Never acquire a topology gate or run connection cleanup while holding this gate.
    private readonly Lock _sessionRefreshCommitGate = new();
    private bool _sessionRefreshCommitCompleted;

    private readonly SharpLinkClient _client;
    private readonly TimeProvider _timeProvider;
    private readonly CancellationTokenSource _cancellation;
    private readonly Func<long, IStreamDispatchState?, ValueTask> _consumerAbandonedCallback;
    private PlainOneWayDeadlineWaiter? _oneWayDeadlineWaiter;
    private PlainOneWayDeadlineOverflow? _oneWayDeadlineOverflow;
    private LateResponseLogLimiter _lateResponseLogLimiter;
    private int _state = (int)ClientConnectionState.Ready;
    private int _auxiliaryActiveCallCount;
    private int _callAdmissionReservations;
    private int _fatalFailureObservedForAdmission;
    private int _plannedSessionRefreshRetirement;
    private SessionRefreshRedirect? _sessionRefreshRedirect;
    private int _disposed;

    public ClientConnection(
        SharpLinkClient client,
        RpcSession session,
        CancellationTokenSource cancellation,
        int maxPendingCalls,
        SharpLinkRuntimeContext runtimeContext,
        string? endpointId = null,
        long endpointGeneration = 0)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        Session = session ?? throw new ArgumentNullException(nameof(session));
        _cancellation = cancellation ?? throw new ArgumentNullException(nameof(cancellation));
        ArgumentNullException.ThrowIfNull(runtimeContext);
        _timeProvider = runtimeContext.TimeProvider;
        _lateResponseLogLimiter = new LateResponseLogLimiter(_timeProvider.TimestampFrequency);
        _consumerAbandonedCallback = OnConsumerAbandonedAsync;
        if (session.PeerTransport is not null && session.IsPlainTcp && Environment.ProcessorCount >= 4)
            PeerReadProgress = new PeerStreamReadProgress();
        PendingCalls = new OutboundPendingTable(
            maxPendingCalls,
            runtimeContext.Codecs,
            this,
            runtimeContext.TimeProvider,
            transportRole: session.TransportRole);
        EndpointId = endpointId;
        EndpointGeneration = endpointGeneration;
    }

    internal void OnTransportDisconnected(Exception? exception)
    {
        try
        {
            _client.HandleConnectionFatalFailure(this,
                exception ?? new SharpLinkException(SharpLinkErrorCode.ConnectionClosed, "Transport closed."));
        }
        finally { DetachTransport(); }
    }

    private void DetachTransport()
    {
        Session.OnDisconnected -= OnTransportDisconnected;
        _client.RemoveRemoteContractManifest(Session);
    }

    internal PeerStreamReadProgress? PeerReadProgress { get; }
    public RpcSession Session { get; }
    public OutboundPendingTable PendingCalls { get; }
    public string? EndpointId { get; }
    public long EndpointGeneration { get; }

    public ClientConnectionState State
        => (ClientConnectionState)Volatile.Read(ref _state);

    public bool CanAcceptCalls
        => IsOwnCallAdmissionOpen &&
           State == ClientConnectionState.Ready &&
           Session.CanAcceptCalls;

    public int ActiveCallCount
        => PendingCalls.ActiveCount + PendingCalls.ActiveInputProducerCount + Volatile.Read(ref _auxiliaryActiveCallCount);

    internal int CallAdmissionReservationCount => Volatile.Read(ref _callAdmissionReservations);

    internal bool HasObservedFatalFailureForAdmission
        => Volatile.Read(ref _fatalFailureObservedForAdmission) != 0;

    internal bool HasPlannedSessionRefreshRetirement
        => Volatile.Read(ref _plannedSessionRefreshRetirement) != 0;

    /// <summary>
    /// The shared redirect that retires this connection's refresh lineage into the newest Ready
    /// replacement. <see langword="null"/> until the connection takes part in a refresh cut.
    /// </summary>
    internal SessionRefreshRedirect? SessionRefreshRedirect
        => Volatile.Read(ref _sessionRefreshRedirect);

    internal bool TryReserveCallAdmission(out ClientConnection admitted)
    {
        if (TryReserveOwnCallAdmission(notifyTestHook: true))
        {
            admitted = this;
            return true;
        }

        var redirect = Volatile.Read(ref _sessionRefreshRedirect);
        if (redirect is null)
        {
            admitted = null!;
            return false;
        }

        // The redirect always targets the newest Ready connection in the lineage, so this is a
        // constant-depth lookup rather than a walk over retired generations. The retry only
        // re-reads the same indirection when a concurrent cut published a newer target between
        // the read and the reservation attempt.
        var candidate = redirect.Current;
        for (var attempt = 0; candidate is not null && attempt < 3; attempt++)
        {
            if (candidate.TryReserveOwnCallAdmission(notifyTestHook: true))
            {
                admitted = candidate;
                return true;
            }
            var next = redirect.Current;
            if (ReferenceEquals(next, candidate))
                break;
            candidate = next;
        }

        admitted = null!;
        return false;
    }

    // A caller prepared for a physical Session may not follow a refresh redirect.
    internal bool TryReserveExactCallAdmission() => TryReserveOwnCallAdmission(notifyTestHook: true);

    internal bool TryReserveSessionRefreshCommit()
    {
        _client.NotifyBeforeSessionRefreshEligibilityCommitForTest(this);
        if (!TryReserveOwnCallAdmission(notifyTestHook: false))
            return false;

        // The reservation only proves the replacement was admission-eligible at this instant.
        // The source cut occurs later when TryCommitSessionRefreshRetirement publishes the
        // shared redirect. This hook freezes the window in between for review regressions.
        _client.NotifyAfterSessionRefreshCommitReservationForTest(this);
        return true;
    }

    /// <summary>
    /// Commits the source-to-replacement cut while the caller holds the topology gate and an
    /// admission reservation on this replacement. A rejected attempt leaves the source unchanged.
    /// </summary>
    internal bool TryCommitSessionRefreshRetirement(ClientConnection source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (ReferenceEquals(source, this))
            throw new ArgumentException("A session-refresh source cannot replace itself.", nameof(source));

        _client.NotifyBeforeSessionRefreshCutLockForTest(this);
        lock (_sessionRefreshCommitGate)
        {
            if (_sessionRefreshCommitCompleted || !CanAcceptCalls || !source.CanAcceptCalls)
                return false;

            var redirect = source.GetOrCreateSessionRefreshRedirect();
            Volatile.Write(ref _sessionRefreshRedirect, redirect);
            _client.NotifyBeforeSessionRefreshCutPublicationForTest(source, this);

            // This single publication is the eligibility cut for ordinary RPC admission on
            // BOTH connections, including readers of older snapshots in the same lineage.
            // The replacement gate excludes fatal publication through this point: failure
            // published first rejects the attempt above; failure published later is post-cut.
            redirect.Publish(this);
            _client.NotifyAfterSessionRefreshCutPublicationForTest(source, this);

            // Retirement bookkeeping may lag the cut; admission already follows the redirect.
            Volatile.Write(ref source._plannedSessionRefreshRetirement, 1);
            _sessionRefreshCommitCompleted = true;
            return true;
        }
    }

    internal void ObserveFatalFailureForAdmission()
    {
        _client.NotifyBeforeFatalFailurePublicationForTest(this);
        lock (_sessionRefreshCommitGate)
        {
            if (_fatalFailureObservedForAdmission != 0)
                return;
            Volatile.Write(ref _fatalFailureObservedForAdmission, 1);
            _client.NotifyAfterFatalFailurePublicationForTest(this);
        }
        // The caller may acquire its topology gate or start cleanup only after releasing this
        // gate, so a refresh holding the topology gate cannot deadlock with fatal publication.
    }

    private bool IsOwnCallAdmissionOpen
    {
        get
        {
            if (Volatile.Read(ref _fatalFailureObservedForAdmission) != 0)
                return false;

            var redirect = Volatile.Read(ref _sessionRefreshRedirect);
            return redirect is null || ReferenceEquals(redirect.Current, this);
        }
    }

    private bool TryReserveOwnCallAdmission(bool notifyTestHook)
    {
        if (!IsOwnCallAdmissionOpen ||
            State != ClientConnectionState.Ready || !Session.CanAcceptCalls)
        {
            return false;
        }

        Interlocked.Increment(ref _callAdmissionReservations);
        if (!IsOwnCallAdmissionOpen ||
            State != ClientConnectionState.Ready || !Session.CanAcceptCalls)
        {
            ReleaseCallAdmissionReservation();
            return false;
        }

        if (notifyTestHook)
            _client.NotifyCallAdmissionReservedForTest(this);
        return true;
    }

    /// <summary>
    /// Releases one anonymous selection reservation if present. Pending-call registration invokes
    /// this as a transfer into pending capacity; test-only direct table registrations therefore
    /// remain valid when no selection reservation exists.
    /// </summary>
    internal void ReleaseCallAdmissionReservation()
    {
        while (true)
        {
            var observed = Volatile.Read(ref _callAdmissionReservations);
            if (observed == 0)
                return;
            if (Interlocked.CompareExchange(
                    ref _callAdmissionReservations,
                    observed - 1,
                    observed) != observed)
            {
                continue;
            }
            if (observed == 1)
                _client.TryAdvancePlannedSessionRefreshRetirement(this);
            return;
        }
    }

    private SessionRefreshRedirect GetOrCreateSessionRefreshRedirect()
    {
        var existing = Volatile.Read(ref _sessionRefreshRedirect);
        if (existing is not null)
            return existing;

        var created = new SessionRefreshRedirect(this);
        return Interlocked.CompareExchange(ref _sessionRefreshRedirect, created, null) ?? created;
    }

    internal void CompletePlannedSessionRefreshRetirement()
        => Volatile.Write(ref _plannedSessionRefreshRetirement, 0);

    internal void AssertStateInvariant()
    {
        var activeCalls = ActiveCallCount;
        if (activeCalls < 0)
            throw new InvalidOperationException("Client connection active call count became negative.");

        var state = State;
        var sessionAcceptsCalls = Session.CanAcceptCalls;
        if (state == ClientConnectionState.Ready && !sessionAcceptsCalls)
        {
            throw new InvalidOperationException(
                "A Ready client connection must reference a Session that accepts new calls at a stable lifecycle boundary.");
        }
        if (state == ClientConnectionState.Draining && sessionAcceptsCalls)
        {
            throw new InvalidOperationException(
                "A Draining client connection must not reference a Session that accepts new calls at a stable lifecycle boundary.");
        }
    }

    public CancellationToken CancellationToken => _cancellation.Token;

    public Func<long, IStreamDispatchState?, ValueTask> ConsumerAbandonedCallback
        => _consumerAbandonedCallback;

    bool IStreamConsumerDeliveryGate.TryAcceptStreamDelivery(long requestId)
        => PendingCalls.TryAcceptStreamData(requestId);

    internal bool ShouldLogLateResponse(out int suppressedCount)
        => _lateResponseLogLimiter.ShouldLog(_timeProvider.GetTimestamp(), out suppressedCount);

    public bool MarkDraining()
    {
        // A received GoAway has already claimed retirement. Otherwise a
        // concurrent last-call completion must observe the local budget.
        Session.PeerTransport?.BeginLocalRetirement();
        if (Interlocked.CompareExchange(
                ref _state,
                (int)ClientConnectionState.Draining,
                (int)ClientConnectionState.Ready) == (int)ClientConnectionState.Ready)
        {
            Session.MarkDraining();
            SharpLinkTelemetry.AddClientRetiringConnections(1);
            return true;
        }

        return false;
    }

    public void Fail(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        ObserveFatalFailureForAdmission();
        var previousState = Interlocked.Exchange(ref _state, (int)ClientConnectionState.Closed);
        if (previousState == (int)ClientConnectionState.Closed)
            return;
        if (previousState == (int)ClientConnectionState.Draining)
            SharpLinkTelemetry.AddClientRetiringConnections(-1);

        exception = Session.PublishedFailure ?? exception;
        List<Exception>? cleanupFailures = null;
        Exception? cancellationException = null;
        try
        {
            _cancellation.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception callbackException)
        {
            cancellationException = callbackException;
        }
        try { PendingCalls.FailAllPendingRequests(exception); }
        catch (Exception cleanupException) { (cleanupFailures ??= []).Add(cleanupException); }
        try { Session.StreamManager.CompleteAll(exception); }
        catch (Exception cleanupException) { (cleanupFailures ??= []).Add(cleanupException); }
        if (cancellationException is not null)
        {
            try { _client.ReportConnectionCancellationCallbackFailure(cancellationException); }
            catch (Exception cleanupException) { (cleanupFailures ??= []).Add(cleanupException); }
        }
        ThrowCleanupFailures(cleanupFailures);
    }

    public bool TryBeginUntrackedCall()
    {
        Interlocked.Increment(ref _auxiliaryActiveCallCount);
        ReleaseCallAdmissionReservation();
        // A pre-cut reservation may start on a planned source, but never after a fatal
        // observation even while physical teardown is waiting for the topology gate.
        if (!HasObservedFatalFailureForAdmission &&
            State == ClientConnectionState.Ready && Session.IsConnected)
            return true;

        ReleaseAuxiliaryActiveCall();
        return false;
    }

    public void EndUntrackedCall() => ReleaseAuxiliaryActiveCall();

    internal PlainOneWayDeadlineWaiter? TryReservePlainOneWayDeadlineWaiter(RpcDeadline deadline)
    {
        if (!ReferenceEquals(_timeProvider, TimeProvider.System))
            return null;
        var remaining = deadline.GetRemaining(_timeProvider);
        if (remaining < PlainOneWayDeadlineWaiter.MinimumTimeout || remaining > SharpLinkTimer.MaximumDelay)
            return null;
        var waiter = Volatile.Read(ref _oneWayDeadlineWaiter) ?? CreateOneWayDeadlineWaiter();
        if (waiter is null || waiter.TryReserve(deadline, skipWaitingSlot: true))
            return waiter;
        return (Volatile.Read(ref _oneWayDeadlineOverflow) ?? CreateOneWayDeadlineOverflow())?.TryReserve(deadline);
    }

    private PlainOneWayDeadlineWaiter? CreateOneWayDeadlineWaiter()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return null;
        var created = new PlainOneWayDeadlineWaiter(_timeProvider);
        var existing = Interlocked.CompareExchange(ref _oneWayDeadlineWaiter, created, null);
        if (existing is not null)
        {
            created.Dispose();
            return existing;
        }
        if (Volatile.Read(ref _disposed) == 0)
            return created;

        // Disposal can cross lazy publication. Only the side which removes the slot closes it.
        Interlocked.Exchange(ref _oneWayDeadlineWaiter, null)?.Dispose();
        return null;
    }

    private PlainOneWayDeadlineOverflow? CreateOneWayDeadlineOverflow()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return null;
        var created = new PlainOneWayDeadlineOverflow(_timeProvider);
        var existing = Interlocked.CompareExchange(ref _oneWayDeadlineOverflow, created, null);
        if (existing is not null)
        {
            created.Dispose();
            return existing;
        }
        if (Volatile.Read(ref _disposed) == 0)
            return created;

        Interlocked.Exchange(ref _oneWayDeadlineOverflow, null)?.Dispose();
        return null;
    }

    public async Task SendClientStreamAsync<T>(
        long requestId,
        ushort streamId,
        IAsyncEnumerable<T> stream,
        IRpcCodec<T> codec,
        CancellationToken cancellationToken = default)
    {
        if (stream is null || codec is null)
        {
            // Older writers can discover a missing input after publishing the Request.
            // Their join may be waiting on another producer that needs this cancellation.
            var failure = new ArgumentNullException(stream is null ? nameof(stream) : nameof(codec));
            if (PendingCalls.TryGetProducerDeadline(requestId, out _))
                PendingCalls.TryComplete(requestId, PendingCallCompletionReason.InvalidClientInput, failure);
            throw failure;
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (!PendingCalls.TryGetProducerDeadline(requestId, streamId, out var deadline, out var poolPendingSizedCredit))
            throw new SharpLinkException(SharpLinkErrorCode.ConnectionClosed, "The owning RPC call is no longer active.");

        Task? callbacks;
        System.Runtime.ExceptionServices.ExceptionDispatchInfo failureToRethrow;
        try
        {
            var exactSizeCodec = codec as IRpcSizedCodec<T>;
            if (exactSizeCodec is not null && !exactSizeCodec.CanExactSize)
                exactSizeCodec = null;
            var sizedCreditMode = RpcSession.ClientSizedCreditMode<T>.ForSerialGeneratedProducer(
                poolPendingSizedCredit && exactSizeCodec is not null);

            // Disposal belongs to production. The peer can answer as soon as it
            // receives clean EOF, so finish disposal before committing that frame.
            await using (var enumerator = stream.GetAsyncEnumerator(cancellationToken))
            {
                while (!cancellationToken.IsCancellationRequested)
                {
                    if (!PendingCalls.TryAcceptProducerProgress(requestId, deadline))
                        throw new SharpLinkException(
                            SharpLinkErrorCode.DeadlineExceeded,
                            "RPC deadline exceeded during client stream production.");
                    if (!await enumerator.MoveNextAsync().ConfigureAwait(false) || cancellationToken.IsCancellationRequested)
                        break;

                    await Session.SendClientStreamChunkAsync(
                        requestId, streamId, enumerator.Current, codec, exactSizeCodec,
                        deadline, _timeProvider, cancellationToken, sizedCreditMode,
                        returnOnCancel: true).ConfigureAwait(false);
                }
            }

            // A credit wait can report cancellation without throwing. Notify the
            // producer once, after disposal, and retain its cancellation as the terminal.
            cancellationToken.ThrowIfCancellationRequested();
            if (!PendingCalls.TryAcceptProducerProgress(requestId, deadline))
                throw new SharpLinkException(
                    SharpLinkErrorCode.DeadlineExceeded,
                    "RPC deadline exceeded before client stream completion.");
            Session.SendClientStreamComplete(requestId, streamId, deadline, _timeProvider, cancellationToken);
            return;
        }
        catch (Exception exception)
        {
            // The same protocol error must reach local credit waiters even
            // when publishing StreamComplete is no longer possible.
            var protocolError = exception as SharpLinkException ?? new SharpLinkException(
                SharpLinkErrorCode.Internal, "Internal client stream error.", exception);
            // A token callback can immediately start another upload. Release this
            // stream's active slot before the winning terminal invokes any callbacks.
            Session.CompleteSendStream(requestId, streamId, protocolError);
            if (!PendingCalls.TryCompletePublishedInputFailure(requestId, exception, streamId, out callbacks))
            {
                // OneWay still owns per-stream tails, including its final discard cleanup.
                try
                {
                    if (!cancellationToken.IsCancellationRequested && Session.IsConnected &&
                        PendingCalls.Contains(requestId) && !deadline.IsExpired(_timeProvider))
                        Session.PublishClientStreamError(requestId, streamId, protocolError, deadline, _timeProvider, cancellationToken);
                }
                catch
                {
                    // A secondary notification failure, including a custom clock
                    // throwing during arbitration, must not replace the producer fault.
                }
                PendingCalls.TryCompletePublishedInputFailure(requestId, exception, failedInput: null, out callbacks);
            }

            // Keep the usual cancellation rethrow synchronous. Only the input
            // that won the terminal can owe a join with application callbacks.
            if (callbacks is null || callbacks.IsCompletedSuccessfully)
                throw;
            failureToRethrow = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(exception);
        }

        await callbacks.ConfigureAwait(false);
        failureToRethrow.Throw();
    }

    void IPendingCallOwner.OnPendingCallRegistrationSucceeded()
    {
        ReleaseCallAdmissionReservation();
    }

    StreamLocalAbortResult IPendingCallOwner.OnDuplexLocalAbort(
        IStreamLocalAbortDispatcher dispatcher, long generation, Exception? exception)
    {
        try { return dispatcher.TryCompleteLocalAbort(generation, exception); }
        catch (Exception failure)
        {
            FailStreamCleanup(failure);
            return StreamLocalAbortResult.ConsumerOwnsCancellation;
        }
    }

    private void FailStreamCleanup(Exception exception)
    {
        try { Fail(exception); }
        finally { _client.HandleConnectionFatalFailure(this, exception); }
    }

    void IPendingCallOwner.OnPendingCallCompleted(in PendingCallCompletion completion)
    {
        if (completion.RequestPublished && ShouldSendCancel(in completion))
            SendPendingCancel(in completion);
    }

    private static bool ShouldSendCancel(in PendingCallCompletion completion)
        => completion.Reason is
            PendingCallCompletionReason.UserCancellation or
            PendingCallCompletionReason.DeadlineExceeded or
            PendingCallCompletionReason.StreamDecodeFailure or
            PendingCallCompletionReason.ConsumerAbandoned ||
            (completion.Reason == PendingCallCompletionReason.SendFailure &&
                completion.Kind is PendingCallKind.ClientStreaming or PendingCallKind.DuplexStreaming) ||
            // OneWay already sends a failure tail for each input on physical writer exit.
            (completion.Reason == PendingCallCompletionReason.InvalidClientInput &&
                completion.Kind != PendingCallKind.OneWayClientStreaming);

    bool IPendingCallOwner.DeferProducerCancellationCallbacks
        => Session.PeerTransport is not null || Session.ReverseTransport is not null;

    void IPendingCallOwner.OnProducerCancellationCallbackFailed(Exception exception)
        => _client.ReportProducerCancellationCallbackFailure(exception);

    void IPendingCallOwner.OnDeadlineCompletionFailed(Exception exception)
        => _client.ReportDeadlineCompletionFailure(exception);

    void IPendingCallOwner.OnPendingCallCapacityIdle()
    {
        _client.TryAdvancePlannedSessionRefreshRetirement(this);
        _client.RetireDrainingConnectionIfIdle(this);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            await Session.DisposeAsync().ConfigureAwait(false);
            return;
        }

        List<Exception>? failures = null;
        try { Fail(new SharpLinkException(SharpLinkErrorCode.ConnectionClosed, "Client connection is disposed.")); }
        catch (Exception exception) { (failures ??= []).Add(exception); }
        try { _cancellation.Dispose(); }
        catch (Exception exception) { (failures ??= []).Add(exception); }
        try { Interlocked.Exchange(ref _oneWayDeadlineWaiter, null)?.Dispose(); }
        catch (Exception exception) { (failures ??= []).Add(exception); }
        try { Interlocked.Exchange(ref _oneWayDeadlineOverflow, null)?.Dispose(); }
        catch (Exception exception) { (failures ??= []).Add(exception); }
        try { PendingCalls.Dispose(); }
        catch (Exception exception) { (failures ??= []).Add(exception); }
        try { await Session.DisposeAsync().ConfigureAwait(false); }
        catch (Exception exception) { (failures ??= []).Add(exception); }
        // A terminal can precede subscription during dial. Do not depend on
        // receiving the notification, even if transport disposal itself failed.
        finally { DetachTransport(); }
        ThrowCleanupFailures(failures);
    }

    private static void ThrowCleanupFailures(List<Exception>? failures)
    {
        if (failures is { Count: 1 })
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failures[0]).Throw();
        if (failures is not null)
            throw new AggregateException(failures);
    }

    private void ReleaseAuxiliaryActiveCall()
    {
        var remaining = Interlocked.Decrement(ref _auxiliaryActiveCallCount);
        if (remaining < 0)
            throw new InvalidOperationException("Client connection auxiliary active call count underflowed.");
        if (remaining == 0)
        {
            _client.TryAdvancePlannedSessionRefreshRetirement(this);
            _client.RetireDrainingConnectionIfIdle(this);
        }
    }

    private static ProtocolV2CancelReason GetCancelReason(PendingCallCompletionReason reason)
        => reason switch
        {
            PendingCallCompletionReason.UserCancellation => ProtocolV2CancelReason.UserCancellation,
            PendingCallCompletionReason.DeadlineExceeded => ProtocolV2CancelReason.DeadlineExceeded,
            PendingCallCompletionReason.ConsumerAbandoned or
            PendingCallCompletionReason.StreamDecodeFailure or
            PendingCallCompletionReason.SendFailure or
            PendingCallCompletionReason.InvalidClientInput => ProtocolV2CancelReason.ConsumerAbandoned,
            _ => throw new ArgumentOutOfRangeException(nameof(reason), reason, null)
        };

    /// <summary>
    /// Tells the peer to stop a call whose Request is already queued but whose caller gave up.
    /// </summary>
    /// <remarks>
    /// Untracked dispatch shapes (plain OneWay) hold no pending entry, so nothing else observes the
    /// terminal reason and therefore nothing else can publish the cancel.
    /// </remarks>
    internal void TrySendDeadlineCancel(long requestId)
        => TrySendCancel(requestId, ProtocolV2CancelReason.DeadlineExceeded);

    private void TrySendCancel(long requestId, ProtocolV2CancelReason reason)
    {
        try
        {
            if (Session.EnqueueCancel(requestId, reason) is { } admission)
                _client.TrackFrameworkTask(admission, "CancelAdmission");
        }
        catch (SharpLinkException error) when (ReferenceEquals(error, Session.PublishedFailure) ||
            !Session.IsConnected && error.Code == SharpLinkErrorCode.ConnectionClosed)
        { }
        catch (Exception failure)
        {
            Session.NotifyDisconnected(failure);
            throw;
        }
    }
}

internal sealed partial class SharpLinkClient
{
    internal void ReportConnectionCancellationCallbackFailure(Exception exception)
        => _logger.LogError(exception, "SharpLink connection cancellation callback failed during teardown.");

    internal void ReportDeadlineCompletionFailure(Exception exception)
        => _logger.LogError(exception, "SharpLink pending request completion failed during deadline processing.");

    internal void ReportProducerCancellationCallbackFailure(Exception exception)
        => _logger.LogError(exception, "SharpLink client-stream producer cancellation callback failed during teardown.");
}

internal struct LateResponseLogLimiter
{
    private readonly long _intervalTimestampTicks;
    private long _nextLogTimestamp;
    private int _suppressedCount;

    internal LateResponseLogLimiter(long timestampFrequency)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(timestampFrequency);
        _intervalTimestampTicks = timestampFrequency > long.MaxValue / 5
            ? long.MaxValue
            : timestampFrequency * 5;
        _nextLogTimestamp = long.MinValue;
    }

    internal long IntervalTimestampTicks => _intervalTimestampTicks;

    internal bool ShouldLog(long timestamp, out int suppressedCount)
    {
        while (true)
        {
            var next = Volatile.Read(ref _nextLogTimestamp);
            if (next != 0 && timestamp < next)
            {
                Interlocked.Increment(ref _suppressedCount);
                suppressedCount = 0;
                return false;
            }

            var newNext = timestamp > long.MaxValue - _intervalTimestampTicks
                ? long.MaxValue
                : timestamp + _intervalTimestampTicks;
            if (Interlocked.CompareExchange(ref _nextLogTimestamp, newNext, next) != next)
                continue;

            suppressedCount = Interlocked.Exchange(ref _suppressedCount, 0);
            return true;
        }
    }
}
