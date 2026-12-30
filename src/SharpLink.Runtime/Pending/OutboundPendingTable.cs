namespace SharpLink.Runtime;

internal enum PendingCallKind : byte
{
    Unary,
    Health,
    ClientStreaming,
    ServerStreaming,
    DuplexStreaming,
    OneWayClientStreaming
}

internal enum PendingCallCompletionReason : byte
{
    Response,
    RemoteError,
    RemoteStreamComplete,
    UserCancellation,
    DeadlineExceeded,
    ConsumerAbandoned,
    LocalStreamComplete,
    SendFailure,
    ConnectionClosed,
    GoAway,
    InvalidClientInput,
    StreamDecodeFailure
}

internal readonly record struct PendingCallCompletion(
    long RequestId,
    PendingCallKind Kind,
    PendingCallCompletionReason Reason,
    IStreamDispatcher? Dispatcher,
    Exception? Exception,
    bool RequestPublished,
    ushort? FailedInput = null)
{
    // Before publication a stream may not have a route yet. Only its captured
    // physical rental can receive the result. GoAway rejects the whole request
    // even if a duplex producer has already started.
    internal static bool RequiresStreamAbort(PendingCallCompletionReason reason, bool published, PendingCallKind kind)
        => reason != PendingCallCompletionReason.ConsumerAbandoned &&
           (!published || (kind == PendingCallKind.DuplexStreaming && reason == PendingCallCompletionReason.SendFailure) ||
               reason is PendingCallCompletionReason.GoAway or
               PendingCallCompletionReason.InvalidClientInput or PendingCallCompletionReason.StreamDecodeFailure or
               PendingCallCompletionReason.UserCancellation or PendingCallCompletionReason.DeadlineExceeded);
}

// A direct invocation hands its counter to the operation before publishing a slot.
// Only the terminal winner may release it after publication.
internal interface ILogicalInvocationOwner
{
    void ReleaseDirectLogicalInvocation();
}

// The owner never observes unary wire errors. Without an attempt observer, the
// result can throw a fresh remote exception directly on its first consumption.
internal interface IUnaryWireErrorPassthrough : IPendingCallOwner { }

internal interface IPendingCallOwner
{
    // Registration accounting precedes any terminal callback. Selection ownership
    // transfers only if the registration can actually return to the caller.
    void OnPendingCallRegistered() { }
    void OnPendingCallRegistrationSucceeded() { }
    StreamLocalAbortResult OnDuplexLocalAbort(
        IStreamLocalAbortDispatcher dispatcher, long generation, Exception? exception)
        => StreamLocalAbortResult.None;
    void OnPendingCallCompleted(in PendingCallCompletion completion);
    void OnResponseStreamCompleted(
        in PendingCallCompletion completion, long dispatcherGeneration, StreamLocalAbortResult localAbort)
        => OnPendingCallCompleted(in completion);
    bool DeferProducerCancellationCallbacks => false;
    void OnProducerCancellationCallbackFailed(Exception exception);

    void OnDeadlineCompletionFailed(Exception exception)
    {
    }

    void OnPendingCallCapacityIdle()
    {
    }
}

/// <summary>
/// Receives the single terminal outcome selected by the pending-call completion race.
/// This stays attached to the existing pending entry, rather than creating a second
/// request lookup for retry or endpoint-admission bookkeeping.
/// </summary>
internal interface IPendingCallCompletionObserver
{
    void OnResponseObserved();
    void OnPendingCallCompleted(in PendingCallCompletion completion);
}

/// <summary>Projects a remotely reported built-in Retry attempt without faulting its operation.</summary>
internal interface IBuiltinWireRetryObserver
{
    bool WireRetryIsArmed { get; }
    bool RequiresRemoteException { get; }
    void MarkReportedWireRetry();
    bool TryRecordTerminal(SharpLinkException error) => false;
}

/// <summary>Optionally keeps an observer alive until its pending entry releases it.</summary>
internal interface IPendingCallObserverLifetime
{
    void RetainPendingCall();
    void ReleasePendingCall();
}

/// <summary>
/// Stores all pending calls for one physical connection in a bounded power-of-two table.
/// </summary>
/// <remarks>
/// A connection starts with an inline slot. Overlap may publish a page directory without
/// moving the original call. Once it leaves, every call uses the directory.
/// A slot contains the complete request ID. Completion removes
/// the slot with one compare/exchange,
/// so response, cancellation, deadline and disconnect races converge on one terminal path. The
/// operation object is returned to its type-specific pool only after its caller observes GetResult.
/// </remarks>
internal sealed partial class OutboundPendingTable : IDisposable, IRequestEmissionFailureObserver
{
    private readonly int _indexMask;
    private readonly int _capacity;
    private readonly object _slotsInitializationGate = new();
    // The two references can only point to the same array. _slots is published
    // after the inline cell is empty and can no longer accept new calls.
    private PageGroup?[]? _slots;
    private PageGroup?[]? _transitionSlots;
    private PendingCall? _inlineSlot;
    private long _inlineRequestId;
    private readonly IRpcCodecProvider _codecProvider;
    private readonly IPendingCallOwner _owner;
    private readonly TimeProvider _timeProvider;
    private readonly SemaphoreSlim _slotAvailable;
    private readonly PendingDeadlineScheduler _deadlineScheduler;
    private int _waiterCount;
    private int _slotAvailableDisposed;
    private int _disposed;
    internal readonly PoolCacheLinePad _padNextIdBefore = default;
    private long _nextId;
    internal readonly PoolCacheLinePad _padActiveSlotsBefore = default;
    private int _activeSlots;
    internal readonly PoolCacheLinePad _padActiveSlotsAfter = default;

    public OutboundPendingTable(
        int capacity,
        IRpcCodecProvider codecProvider,
        IPendingCallOwner owner,
        TimeProvider timeProvider,
        PeerTransportRole transportRole = PeerTransportRole.Dialer)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        if (!System.Numerics.BitOperations.IsPow2(capacity))
            throw new ArgumentException("Pending request capacity must be a power of two.", nameof(capacity));
        if (capacity > SharpLinkProtocolOptions.MaximumPendingRequestsPerConnection)
        {
            throw new ArgumentOutOfRangeException(
                nameof(capacity),
                $"Pending request capacity cannot exceed {SharpLinkProtocolOptions.MaximumPendingRequestsPerConnection}.");
        }

        ArgumentNullException.ThrowIfNull(codecProvider);
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(timeProvider);

        _capacity = capacity;
        _indexMask = capacity - 1;
        // Store the last issued wire ID so ordinary one-way calls and every pending
        // shape share one sequence. The first Dialer/Listener ID is 1/2 respectively.
        _nextId = transportRole switch
        {
            PeerTransportRole.Dialer => -1L,
            PeerTransportRole.Listener => 0L,
            _ => throw new ArgumentOutOfRangeException(nameof(transportRole))
        };
        _codecProvider = codecProvider;
        _owner = owner;
        _timeProvider = timeProvider;
        _slotAvailable = new SemaphoreSlim(0, capacity);
        _deadlineScheduler = new PendingDeadlineScheduler(
            _timeProvider,
            ScanExpiredDeadlines);
    }

    internal Action<long>? BeforePostRegistrationCancelForTests { get; set; }

    public int Capacity => _capacity;

    internal int ActiveCount => Volatile.Read(ref _activeSlots);

    public RpcRequestOperation<T> Rent<T>(out long id)
        => Rent(_codecProvider.GetCodec<T>(), out id);

    public RpcRequestOperation<T> Rent<T>(IRpcCodec<T> responseCodec, out long id)
        => Rent(
            responseCodec,
            PendingCallKind.Unary,
            default,
            CancellationToken.None,
            out id);

    public RpcRequestOperation<T> Rent<T>(
        IRpcCodec<T> responseCodec,
        PendingCallKind kind,
        RpcDeadline deadline,
        CancellationToken cancellationToken,
        out long id,
        IPendingCallCompletionObserver? completionObserver = null,
        bool hasResponsePayload = true,
        bool responseNullable = false,
        ILogicalInvocationOwner? logicalOwner = null)
    {
        // A supplied logical count belongs to this registration attempt, including
        // a rejection before a pending slot exists.
        try
        {
            ArgumentNullException.ThrowIfNull(responseCodec);
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        }
        catch
        {
            logicalOwner?.ReleaseDirectLogicalInvocation();
            throw;
        }
        if (TryRent(
                responseCodec, kind, deadline, cancellationToken, hasResponsePayload, responseNullable,
                completionObserver, out id, out var operation, logicalOwner))
            return operation;

        throw CreateResourceExhaustedException();
    }

    public ValueTask<PendingRequestLease<T>> RentAsync<T>(
        bool waitForSlot,
        RpcDeadline deadline,
        CancellationToken cancellationToken)
        => RentAsync(
            _codecProvider.GetCodec<T>(),
            PendingCallKind.Unary,
            deadline,
            waitForSlot,
            cancellationToken);

    public ValueTask<PendingRequestLease<T>> RentAsync<T>(
        IRpcCodec<T> responseCodec,
        bool waitForSlot,
        RpcDeadline deadline,
        CancellationToken cancellationToken)
        => RentAsync(
            responseCodec,
            PendingCallKind.Unary,
            deadline,
            waitForSlot,
            cancellationToken);

    public async ValueTask<PendingRequestLease<T>> RentAsync<T>(
        IRpcCodec<T> responseCodec,
        PendingCallKind kind,
        RpcDeadline deadline,
        bool waitForSlot,
        CancellationToken cancellationToken,
        IPendingCallCompletionObserver? completionObserver = null,
        bool hasResponsePayload = true,
        bool responseNullable = false)
    {
        ArgumentNullException.ThrowIfNull(responseCodec);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (TryRent(
                responseCodec, kind, deadline, cancellationToken, hasResponsePayload, responseNullable,
                completionObserver, out var id, out var operation))
            return new PendingRequestLease<T>(id, operation);
        if (!waitForSlot)
            throw CreateResourceExhaustedException();

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            Interlocked.Increment(ref _waiterCount);
            try
            {
                // Close the race where disposal starts after the pre-increment check but before
                // this waiter begins using the semaphore.
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

                if (TryRent(
                        responseCodec, kind, deadline, cancellationToken, hasResponsePayload, responseNullable,
                        completionObserver, out id, out operation))
                    return new PendingRequestLease<T>(id, operation);

                if (!deadline.HasValue)
                {
                    await _slotAvailable.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    if (!await SharpLinkTimer.WaitAsync(
                            _slotAvailable,
                            deadline,
                            _timeProvider,
                            cancellationToken).ConfigureAwait(false))
                    {
                        throw CreateDeadlineExceededException();
                    }
                }
            }
            finally
            {
                var remainingWaiters = Interlocked.Decrement(ref _waiterCount);
                if (Volatile.Read(ref _disposed) != 0)
                {
                    if (remainingWaiters == 0)
                        DisposeSlotAvailable();
                    else
                        SignalSlotAvailable();
                }
            }

            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (TryRent(
                    responseCodec, kind, deadline, cancellationToken, hasResponsePayload, responseNullable,
                    completionObserver, out id, out operation))
                return new PendingRequestLease<T>(id, operation);
        }
    }

    public long RegisterStream(
        PendingCallKind kind,
        IStreamDispatcher dispatcher,
        RpcDeadline deadline,
        CancellationToken cancellationToken,
        IPendingCallCompletionObserver? completionObserver = null)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (kind is not (PendingCallKind.ServerStreaming or PendingCallKind.DuplexStreaming))
            throw new ArgumentOutOfRangeException(nameof(kind));

        if (TryRegister(
                kind,
                operation: null,
                dispatcher,
                deadline,
                cancellationToken,
                out var id,
                completionObserver))
        {
            return id;
        }

        throw CreateResourceExhaustedException();
    }

    public PendingRequestLease<RpcEmptyRequest> RegisterOneWayClientStream(
        RpcDeadline deadline,
        CancellationToken cancellationToken,
        IPendingCallCompletionObserver? completionObserver = null)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var operation = RpcOperationPool<RpcEmptyRequest>.Rent();
        var published = false;
        if (TryRegister(
                PendingCallKind.OneWayClientStreaming,
                operation,
                dispatcher: null,
                deadline,
                cancellationToken,
                out var id,
                RpcEmptyRequestCodec.Instance,
                completionObserver,
                hasResponsePayload: false,
                responseNullable: false,
                ref published))
        {
            return new PendingRequestLease<RpcEmptyRequest>(id, operation);
        }

        operation.ReturnError();
        throw CreateResourceExhaustedException();
    }

    public bool Dispatch(long id, ref ReadOnlySequence<byte> payload, SharpLinkMetadata? headers = null)
    {
        ref var slot = ref ReadSlot(id);
        while (true)
        {
            var current = Volatile.Read(ref slot);
            if (current is null || current.Id != id)
                return false;

            bool deadlineExpired;
            lock (current.CompletionGate)
            {
                if (!ReferenceEquals(Volatile.Read(ref slot), current) || current.Id != id)
                    continue;

                if (!TrySampleDeadline(ref slot, current, id, out deadlineExpired))
                    continue;
                // Response acknowledges server/duplex streams; StreamComplete owns their end.
                if (!deadlineExpired &&
                    current.Kind is PendingCallKind.ServerStreaming or PendingCallKind.DuplexStreaming)
                {
                    current.ResponseObservation?.RecordHeaders(headers);
                    current.CompletionObserver?.OnResponseObserved();
                    return true;
                }

                var exchanged = Interlocked.CompareExchange(ref slot, null, current);
                if (!ReferenceEquals(exchanged, current))
                    continue;
            }

            if (!deadlineExpired)
                current.ResponseObservation?.RecordHeaders(headers);
            var reason = deadlineExpired
                ? PendingCallCompletionReason.DeadlineExceeded
                : PendingCallCompletionReason.Response;
            CompleteTakenCall(current, reason, exception: null, ref payload);
            return true;
        }
    }

    public bool DispatchError(long id, Exception exception)
        => TryComplete(id, PendingCallCompletionReason.RemoteError, exception);

    internal bool DispatchWireError(long id, in ProtocolV2Error error, SharpLinkMetadata? headers = null)
    {
        // DispatchError and TryComplete can receive previously thrown or shared
        // exceptions. Only the wire decoder can establish exclusive ownership here.
        var exception = SharpLinkResourceExhaustion.CreateRemote(error.Code, error.DetailCode, error.Message);
        if (!TryTakeMatchingCall(id, PendingCallCompletionReason.RemoteError, out var claimed, out var deadlineExpired))
            return false;

        var call = claimed!;
        var payload = ReadOnlySequence<byte>.Empty;
        if (deadlineExpired)
        {
            CompleteTakenCall(call, PendingCallCompletionReason.DeadlineExceeded, null, ref payload);
            return true;
        }

        call.ResponseObservation?.RecordHeaders(headers);
        // The physical connection ignores Unary errors. No attempt observer can
        // see this instance before publication, so its first throw belongs to GetResult.
        if (call.Kind == PendingCallKind.Unary && call.CompletionObserver is null && _owner is IUnaryWireErrorPassthrough)
            call.Operation!.PrepareFreshWireError(exception);
        CompleteTakenCall(call, PendingCallCompletionReason.RemoteError, exception, ref payload);
        return true;
    }

    internal bool DispatchWireUnavailable(
        long id,
        ReadOnlySequence<byte> payload,
        ProtocolV2FrameFlags flags,
        int maxErrorMessageBytes, SharpLinkMetadata? headers = null)
    {
        ProtocolV2PayloadCodec.ValidateErrorPayload(payload, maxErrorMessageBytes);
        if (!TryTakeMatchingCall(id, PendingCallCompletionReason.RemoteError, out var claimed, out var deadlineExpired))
            return false;

        var call = claimed!;
        var emptyPayload = ReadOnlySequence<byte>.Empty;
        if (!deadlineExpired)
            call.ResponseObservation?.RecordHeaders(headers);
        if (!deadlineExpired && call.Kind == PendingCallKind.Unary && call.Operation is not null &&
            call.CompletionObserver is IBuiltinWireRetryObserver { WireRetryIsArmed: true } retry)
        {
            SharpLinkException? remoteException = null;
            if (retry.RequiresRemoteException)
            {
                var error = ProtocolV2PayloadCodec.ReadError(payload, flags, maxErrorMessageBytes);
                remoteException = SharpLinkResourceExhaustion.CreateRemote(
                    error.Code,
                    error.DetailCode,
                    error.Message);
            }
            CompleteTakenCall(call, PendingCallCompletionReason.RemoteError, remoteException, ref emptyPayload, retry);
            return true;
        }

        if (deadlineExpired)
        {
            CompleteTakenCall(
                call,
                PendingCallCompletionReason.DeadlineExceeded,
                exception: null,
                ref emptyPayload);
            return true;
        }

        var decodedError = ProtocolV2PayloadCodec.ReadError(payload, flags, maxErrorMessageBytes);
        var exception = SharpLinkResourceExhaustion.CreateRemote(
            decodedError.Code,
            decodedError.DetailCode,
            decodedError.Message);
        if (call.Kind == PendingCallKind.Unary && call.Operation is not null &&
            call.CompletionObserver is IBuiltinWireRetryObserver observer && observer.TryRecordTerminal(exception))
        {
            CompleteTakenCall(call, PendingCallCompletionReason.RemoteError, exception, ref emptyPayload, observer);
            return true;
        }
        CompleteTakenCall(
            call,
            PendingCallCompletionReason.RemoteError,
            exception,
            ref emptyPayload);
        return true;
    }

    void IRequestEmissionFailureObserver.OnRequestEmissionFailure(long requestId, Exception exception)
    {
        var deadlineExceeded = exception is SharpLinkException { Code: SharpLinkErrorCode.DeadlineExceeded };
        CompleteTransportFailure(
            requestId,
            deadlineExceeded ? PendingCallCompletionReason.DeadlineExceeded : PendingCallCompletionReason.SendFailure,
            deadlineExceeded ? null : exception);
    }

    public bool TryComplete(
        long id,
        PendingCallCompletionReason reason,
        Exception? exception = null,
        SharpLinkMetadata? trailers = null)
    {
        if (!TryTakeMatchingCall(id, reason, out var call, out var deadlineExpired))
            return false;

        if (deadlineExpired && reason != PendingCallCompletionReason.DeadlineExceeded)
        {
            reason = PendingCallCompletionReason.DeadlineExceeded;
            exception = null;
        }

        if (reason == PendingCallCompletionReason.RemoteStreamComplete)
            call!.ResponseObservation?.RecordTrailers(trailers);
        var emptyPayload = ReadOnlySequence<byte>.Empty;
        CompleteTakenCall(call!, reason, exception, ref emptyPayload);
        return true;
    }

    public bool TryAcceptStreamData(long id)
    {
        ref var slot = ref ReadSlot(id);
        var current = Volatile.Read(ref slot);
        if (current is null || current.Id != id ||
            current.Kind is not (PendingCallKind.ServerStreaming or PendingCallKind.DuplexStreaming))
        {
            return false;
        }

        PendingCall? expiredCall = null;
        lock (current.CompletionGate)
        {
            if (!ReferenceEquals(Volatile.Read(ref slot), current) || current.Id != id ||
                current.Kind is not (PendingCallKind.ServerStreaming or PendingCallKind.DuplexStreaming))
            {
                return false;
            }

            if (!TrySampleDeadline(ref slot, current, id, out var expired))
                return false;
            if (!expired)
                return true;

            var exchanged = Interlocked.CompareExchange(ref slot, null, current);
            if (!ReferenceEquals(exchanged, current))
                return false;
            expiredCall = current;
        }

        var emptyPayload = ReadOnlySequence<byte>.Empty;
        CompleteTakenCall(
            expiredCall!, PendingCallCompletionReason.DeadlineExceeded, exception: null, ref emptyPayload);
        return false;
    }

    /// <summary>
    /// Validates producer progress against the authoritative request slot without acquiring the
    /// pending-call completion gate for every stream item. The deadline belongs to the same
    /// pending generation and was captured under that gate when stream production started.
    /// Expiration falls back to the pending table's single terminal authority.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryAcceptProducerProgress(long id, RpcDeadline deadline)
    {
        if (!Contains(id))
            return false;
        if (!deadline.IsExpired(_timeProvider))
            return !deadline.HasValue || ReferenceEquals(_timeProvider, TimeProvider.System) || Contains(id);

        TryComplete(id, PendingCallCompletionReason.DeadlineExceeded);
        return false;
    }

    public bool Contains(long id)
    {
        ref var slot = ref ReadSlot(id);
        var call = Volatile.Read(ref slot);
        return call is not null && id != 0 && call.MatchesSlot(ref slot, id);
    }

    public CancellationToken GetProducerCancellationToken(long id)
    {
        ref var slot = ref ReadSlot(id);
        if (Volatile.Read(ref slot) is { } call && call.Id == id)
        {
            lock (call.CompletionGate)
            {
                if (ReferenceEquals(Volatile.Read(ref slot), call) && call.Id == id)
                    return call.ProducerCancellationToken;
            }
        }
        return new CancellationToken(canceled: true);
    }

    public bool TryGetProducerDeadline(long id, out RpcDeadline deadline)
        => TryGetProducerDeadline(id, 0, out deadline, out _);

    internal bool TryGetProducerDeadline(long id, ushort streamId,
        out RpcDeadline deadline, out bool poolPendingSizedCredit)
    {
        poolPendingSizedCredit = false;
        ref var slot = ref ReadSlot(id);
        var current = Volatile.Read(ref slot);
        if (current is null || current.Id != id ||
            current.Kind is not (PendingCallKind.OneWayClientStreaming or
                                 PendingCallKind.ClientStreaming or
                                 PendingCallKind.DuplexStreaming))
        {
            deadline = default;
            return false;
        }

        lock (current.CompletionGate)
        {
            if (!ReferenceEquals(Volatile.Read(ref slot), current) || current.Id != id ||
                current.Kind is not (PendingCallKind.OneWayClientStreaming or
                                     PendingCallKind.ClientStreaming or
                                     PendingCallKind.DuplexStreaming))
            {
                deadline = default;
                return false;
            }

            deadline = current.Deadline;
            poolPendingSizedCredit = streamId != 0 &&
                current.InputProducer is { } admission && streamId <= admission.PooledSizedCreditInputCount;
            return true;
        }
    }

    public long AllocateRequestId()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return NextRequestId();
    }

    private sealed record GoAwayBound(ulong LastAccepted, SharpLinkException Reason);
    private GoAwayBound? _goAway;

    // One session reader publishes the bound. Earlier reservations may still
    // enter OnRegistered after this scan has passed their page.
    internal void ApplyGoAway(ulong lastAccepted, SharpLinkException reason)
    {
        var bound = new GoAwayBound(lastAccepted, reason);
        if (Volatile.Read(ref _goAway) is { } previous && previous.LastAccepted < lastAccepted)
            throw ProtocolV2FrameParser.Violation("GoAway cannot increase the accepted request bound.");
        Interlocked.Exchange(ref _goAway, bound);
        FailPendingRequests(reason, bound);
    }

    public void FailAllPendingRequests(Exception exception)
        => FailPendingRequests(exception, null);

    private void FailPendingRequests(Exception exception, GoAwayBound? bound)
    {
        ArgumentNullException.ThrowIfNull(exception);
        List<Exception>? failures = null;
        var slots = Volatile.Read(ref _slots);
        if (slots is null)
        {
            FailPendingSlot(ref _inlineSlot, exception, ref failures, bound);
            slots = Volatile.Read(ref _transitionSlots);
        }
        if (slots is not null)
        {
            var index = -1;
            while (TryPinNextPage(slots, ref index, out var cells))
            {
                try
                {
                    foreach (ref var cell in cells.AsSpan())
                        FailPendingSlot(ref cell, exception, ref failures, bound);
                }
                finally { ReleasePageDuringDrain(index, ref failures); }
            }
        }
        ThrowTerminalCleanupFailures(failures);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void FailPendingSlot(ref PendingCall? slot, Exception exception, ref List<Exception>? failures,
        GoAwayBound? bound, long? expectedId = null)
    {
        if (TryTakeTransportFailure(ref slot, expectedId, out var call, out var deadlineExpired, ref failures, bound))
        {
            CompleteTransportFailureCall(
                call!,
                deadlineExpired
                    ? PendingCallCompletionReason.DeadlineExceeded
                    : bound is null ? PendingCallCompletionReason.ConnectionClosed : PendingCallCompletionReason.GoAway,
                deadlineExpired ? null : exception,
                ref failures);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        List<Exception>? failures = null;
        try
        {
            try { _deadlineScheduler.Dispose(); }
            catch (Exception exception) { (failures ??= []).Add(exception); }
            try
            {
                FailAllPendingRequests(new SharpLinkException(
                    SharpLinkErrorCode.ConnectionClosed,
                    "Pending request table is disposed."));
            }
            catch (Exception exception) { (failures ??= []).Add(exception); }
        }
        finally
        {
            DropPageCache(ref failures);
            if (Volatile.Read(ref _waiterCount) == 0)
                DisposeSlotAvailable();
            else
                SignalSlotAvailable();
        }
        ThrowTerminalCleanupFailures(failures);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int SlotIndexForId(long id) => (int)((id >> 1) & _indexMask);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private long NextRequestId()
    {
        // Only the even sequence can wrap through the reserved connection ID.
        var id = Interlocked.Add(ref _nextId, 2);
        return id != 0 ? id : Interlocked.Add(ref _nextId, 2);
    }

    private static SharpLinkException CreateResourceExhaustedException()
        => SharpLinkResourceExhaustion.Create(
            SharpLinkResourceExhaustion.PendingRequestCapacity,
            "Pending request capacity is exhausted (pending_request_capacity).");

    private static SharpLinkException CreateDeadlineExceededException()
        => new(SharpLinkErrorCode.DeadlineExceeded, "Timed out waiting for pending request capacity.");
}

internal readonly record struct PendingRequestLease<T>(long Id, RpcRequestOperation<T> Operation);
