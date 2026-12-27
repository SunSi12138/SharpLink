namespace SharpLink.Client;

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
    bool RequestPublished);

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
/// A connection starts with an inline slot. Overlap may publish a flat table without
/// moving the original call; once that call leaves, the flat table is the only route.
/// A slot contains the complete request ID. Completion removes
/// the slot with one compare/exchange,
/// so response, cancellation, deadline and disconnect races converge on one terminal path. The
/// operation object is returned to its type-specific pool only after its caller observes GetResult.
/// </remarks>
internal sealed partial class PendingRequestTable : IDisposable, IRequestEmissionFailureObserver
{
    private readonly int _indexMask;
    private readonly int _capacity;
    private readonly object _slotsInitializationGate = new();
    // The two references can only point to the same array. _slots is published
    // after the inline cell is empty and can no longer accept new calls.
    private PendingCall?[]? _slots;
    private PendingCall?[]? _transitionSlots;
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

    public PendingRequestTable(
        int capacity,
        IRpcCodecProvider codecProvider,
        IPendingCallOwner owner,
        TimeProvider timeProvider)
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
        SharpLinkClient? logicalOwner = null)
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

    public bool Dispatch(long id, ref ReadOnlySequence<byte> payload)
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
                    current.CompletionObserver?.OnResponseObserved();
                    return true;
                }

                var exchanged = Interlocked.CompareExchange(ref slot, null, current);
                if (!ReferenceEquals(exchanged, current))
                    continue;
                current.WaitUntilRegistered();
            }

            var reason = deadlineExpired
                ? PendingCallCompletionReason.DeadlineExceeded
                : PendingCallCompletionReason.Response;
            CompleteTakenCall(current, reason, exception: null, ref payload);
            return true;
        }
    }

    public bool DispatchError(long id, Exception exception)
        => TryComplete(id, PendingCallCompletionReason.RemoteError, exception);

    internal bool DispatchWireError(long id, in ProtocolV2Error error)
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

        // The physical connection ignores Unary errors. No attempt observer can
        // see this instance before publication, so its first throw belongs to GetResult.
        if (call.Kind == PendingCallKind.Unary && call.CompletionObserver is null && _owner is ClientConnection)
            call.Operation!.PrepareFreshWireError(exception);
        CompleteTakenCall(call, PendingCallCompletionReason.RemoteError, exception, ref payload);
        return true;
    }

    internal bool DispatchWireUnavailable(
        long id,
        ReadOnlySequence<byte> payload,
        ProtocolV2FrameFlags flags,
        int maxErrorMessageBytes)
    {
        ProtocolV2PayloadCodec.ValidateErrorPayload(payload, maxErrorMessageBytes);
        if (!TryTakeMatchingCall(id, PendingCallCompletionReason.RemoteError, out var claimed, out var deadlineExpired))
            return false;

        var call = claimed!;
        var emptyPayload = ReadOnlySequence<byte>.Empty;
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
        Exception? exception = null)
    {
        if (!TryTakeMatchingCall(id, reason, out var call, out var deadlineExpired))
            return false;

        if (deadlineExpired && reason != PendingCallCompletionReason.DeadlineExceeded)
        {
            reason = PendingCallCompletionReason.DeadlineExceeded;
            exception = null;
        }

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
            current.WaitUntilRegistered();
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
        if (Volatile.Read(ref slot) is { } call)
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

    public void FailAllPendingRequests(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        List<Exception>? failures = null;
        var slots = Volatile.Read(ref _slots);
        if (slots is null)
        {
            FailPendingSlot(ref _inlineSlot, exception, ref failures);
            slots = Volatile.Read(ref _transitionSlots);
        }
        if (slots is not null)
        {
            for (var index = 0; index < slots.Length; index++)
                FailPendingSlot(ref slots[index], exception, ref failures);
        }
        ThrowTerminalCleanupFailures(failures);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void FailPendingSlot(ref PendingCall? slot, Exception exception, ref List<Exception>? failures)
    {
        if (TryTakeTransportFailure(ref slot, expectedId: null, out var call, out var deadlineExpired, ref failures))
        {
            CompleteTransportFailureCall(
                call!,
                deadlineExpired
                    ? PendingCallCompletionReason.DeadlineExceeded
                    : PendingCallCompletionReason.ConnectionClosed,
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
            if (Volatile.Read(ref _waiterCount) == 0)
                DisposeSlotAvailable();
            else
                SignalSlotAvailable();
        }
        ThrowTerminalCleanupFailures(failures);
    }

    private bool TryRent<T>(
        IRpcCodec<T> responseCodec,
        PendingCallKind kind,
        RpcDeadline deadline,
        CancellationToken cancellationToken,
        bool hasResponsePayload,
        bool responseNullable,
        IPendingCallCompletionObserver? completionObserver,
        out long id,
        out RpcRequestOperation<T> operation,
        SharpLinkClient? logicalOwner = null)
    {
        var published = false;
        RpcRequestOperation<T>? rented = null;
        try
        {
            rented = RpcOperationPool<T>.Rent();
            rented.SetLogicalOwner(logicalOwner);
            if (TryRegister(kind, rented, dispatcher: null, deadline, cancellationToken, out id,
                    responseCodec, completionObserver, hasResponsePayload, responseNullable, ref published))
            {
                operation = rented;
                return true;
            }
            operation = null!;
            return false;
        }
        finally
        {
            // Publication transfers logical completion to the same winner as the result.
            if (!published)
            {
                rented?.ReturnError();
                logicalOwner?.ReleaseDirectLogicalInvocation();
            }
        }
    }

    private bool TryRegister<T>(
        PendingCallKind kind,
        RpcRequestOperation<T> operation,
        IStreamDispatcher? dispatcher,
        RpcDeadline deadline,
        CancellationToken cancellationToken,
        out long id,
        IRpcCodec<T> responseCodec,
        IPendingCallCompletionObserver? completionObserver,
        bool hasResponsePayload,
        bool responseNullable,
        ref bool published)
    {
        if (!TryAcquireCapacity())
        {
            id = 0;
            return false;
        }

        try
        {
            var slots = Volatile.Read(ref _slots);
            var reservedIndex = -1;
            if (slots is null)
            {
                if (Volatile.Read(ref _transitionSlots) is null && Volatile.Read(ref _inlineSlot) is null)
                {
                    id = NextRequestId();
                    operation.Initialize(id, responseCodec, hasResponsePayload, responseNullable);
                    var call = PendingCall.Rent(this, id, kind, operation, dispatcher, deadline,
                        cancellationToken, completionObserver);
                    if (TryInstallInline(call, id))
                    {
                        published = true;
                        OnRegistered(call, id, deadline, cancellationToken);
                        CompleteRegistrationIfDisposed(id);
                        return true;
                    }
                    call.ReturnUnused();
                }
                slots = PrepareFlatSlots(out reservedIndex);
            }

            while (true)
            {
                for (var attempt = 0; attempt < slots.Length; attempt++)
                {
                    id = NextRequestId();
                    var index = (int)(id & _indexMask);
                    if (Volatile.Read(ref slots[index]) is not null ||
                        index == reservedIndex && Volatile.Read(ref _inlineSlot) is not null)
                        continue;

                    operation.Initialize(id, responseCodec, hasResponsePayload, responseNullable);
                    var call = PendingCall.Rent(
                        this,
                        id,
                        kind,
                        operation,
                        dispatcher,
                        deadline,
                        cancellationToken,
                        completionObserver);
                    if (Interlocked.CompareExchange(ref slots[index], call, null) is null)
                    {
                        published = true;
                        OnRegistered(call, id, deadline, cancellationToken);
                        CompleteRegistrationIfDisposed(id);
                        return true;
                    }

                    call.ReturnUnused();
                }

                // A capacity reservation guarantees that some physical slot is free. Concurrent
                // registrars can consume the request IDs that map to that slot, so retry another
                // bounded round instead of reporting false resource exhaustion.
                Thread.Yield();
            }
        }
        catch
        {
            if (!published)
                ReleaseCapacity();
            else
                _ = ConsumeFailedRegistrationAsync(operation);
            throw;
        }
    }

    // A published operation belongs to the terminal winner, even if a clock callback
    // completed it before registration threw. No caller will receive its single read.
    private static async Task ConsumeFailedRegistrationAsync<T>(RpcRequestOperation<T> operation)
    {
        try { _ = await operation.AsValueTask().ConfigureAwait(false); }
        catch { /* Preserve the registration failure. */ }
    }

    private bool TryRegister(
        PendingCallKind kind,
        IRpcOperation? operation,
        IStreamDispatcher? dispatcher,
        RpcDeadline deadline,
        CancellationToken cancellationToken,
        out long id,
        IPendingCallCompletionObserver? completionObserver = null)
    {
        if (!TryAcquireCapacity())
        {
            id = 0;
            return false;
        }

        var published = false;
        try
        {
            var slots = Volatile.Read(ref _slots);
            var reservedIndex = -1;
            if (slots is null)
            {
                if (Volatile.Read(ref _transitionSlots) is null && Volatile.Read(ref _inlineSlot) is null)
                {
                    id = NextRequestId();
                    var call = PendingCall.Rent(this, id, kind, operation, dispatcher, deadline,
                        cancellationToken, completionObserver);
                    if (TryInstallInline(call, id))
                    {
                        published = true;
                        OnRegistered(call, id, deadline, cancellationToken);
                        CompleteRegistrationIfDisposed(id);
                        return true;
                    }
                    call.ReturnUnused();
                }
                slots = PrepareFlatSlots(out reservedIndex);
            }

            while (true)
            {
                for (var attempt = 0; attempt < slots.Length; attempt++)
                {
                    id = NextRequestId();
                    var index = (int)(id & _indexMask);
                    if (Volatile.Read(ref slots[index]) is not null ||
                        index == reservedIndex && Volatile.Read(ref _inlineSlot) is not null)
                        continue;

                    var call = PendingCall.Rent(
                        this,
                        id,
                        kind,
                        operation,
                        dispatcher,
                        deadline,
                        cancellationToken,
                        completionObserver);
                    if (Interlocked.CompareExchange(ref slots[index], call, null) is null)
                    {
                        published = true;
                        OnRegistered(call, id, deadline, cancellationToken);
                        CompleteRegistrationIfDisposed(id);
                        return true;
                    }

                    call.ReturnUnused();
                }

                // A capacity reservation guarantees that some physical slot is free. Concurrent
                // registrars can consume the request IDs that map to that slot, so retry another
                // bounded round instead of reporting false resource exhaustion.
                Thread.Yield();
            }
        }
        catch
        {
            if (!published)
                ReleaseCapacity();
            throw;
        }
    }

    private bool TryAcquireCapacity()
    {
        var active = Interlocked.Increment(ref _activeSlots);
        if (active <= _capacity)
            return true;

        RefundRejectedCapacity();
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void RefundRejectedCapacity()
    {
        var remaining = Interlocked.Decrement(ref _activeSlots);
        if (remaining < 0)
            throw new InvalidOperationException("Pending request capacity accounting underflowed.");

        if (remaining < _capacity && Volatile.Read(ref _waiterCount) != 0)
            SignalSlotAvailable();

        if (remaining == 0)
            _owner.OnPendingCallCapacityIdle();
    }

    private void OnRegistered(
        PendingCall call,
        long id,
        RpcDeadline deadline,
        CancellationToken cancellationToken)
    {
        _owner.OnPendingCallRegistered();
        call.MarkRegistered();
        // A MeterListener can synchronously cancel this request. It must never
        // wait for this thread to mark the call registered. From here on even
        // the listener may have returned 'call' to the pool and reused it.
        SharpLinkTelemetry.AddPendingRequests(1);
        try
        {
            if (deadline.HasValue)
                _deadlineScheduler.Observe(deadline);
            if (cancellationToken.IsCancellationRequested)
            {
                BeforePostRegistrationCancelForTests?.Invoke(id);
                TryComplete(id, PendingCallCompletionReason.UserCancellation);
            }
        }
        catch (Exception failure)
        {
            AbortRegistration(id, failure);
            throw;
        }
    }

    private void CompleteRegistrationIfDisposed(long id)
    {
        if (Volatile.Read(ref _disposed) != 0)
            TryComplete(id, PendingCallCompletionReason.ConnectionClosed);

        // Until registration returns, the invoking code releases its own selection
        // reservation on failure. Transferring it earlier can consume a second caller's.
        _owner.OnPendingCallRegistrationSucceeded();
    }

    // Caller has checked the slot and ID under CompletionGate. The gate is
    // reentrant: an application clock can synchronously cancel the call and
    // rent the same pooled object into this slot before GetTimestamp returns.
    private bool TrySampleDeadline(ref PendingCall? slot, PendingCall current, long id, out bool expired)
    {
        var deadline = current.Deadline;
        expired = deadline.IsExpired(_timeProvider);
        return !deadline.HasValue || ReferenceEquals(_timeProvider, TimeProvider.System) ||
            ReferenceEquals(Volatile.Read(ref slot), current) && current.Id == id;
    }

    private bool TryTakeMatchingCall(
        long id,
        PendingCallCompletionReason reason,
        out PendingCall? call,
        out bool deadlineExpired)
    {
        ref var slot = ref ReadSlot(id);
        while (true)
        {
            var current = Volatile.Read(ref slot);
            if (current is null || current.Id != id)
            {
                call = null;
                deadlineExpired = false;
                return false;
            }

            lock (current.CompletionGate)
            {
                if (!ReferenceEquals(Volatile.Read(ref slot), current) || current.Id != id)
                    continue;

                // Decompression runs before TryAcceptStreamData. Apply the same shape
                // check under this gate without sampling the deadline a second time.
                if (reason == PendingCallCompletionReason.StreamDecodeFailure &&
                    current.Kind is not (PendingCallKind.ServerStreaming or PendingCallKind.DuplexStreaming))
                {
                    call = null;
                    deadlineExpired = false;
                    return false;
                }

                // Sample the authoritative monotonic boundary while owning the same
                // completion gate that claims/removes the terminal slot. A response that
                // wins before the boundary remains a response even if completion work is
                // descheduled until after the boundary; a response claiming after it loses.
                if (!TrySampleDeadline(ref slot, current, id, out deadlineExpired))
                    continue;

                // A missing slot alone cannot tell a disposing reader whether the
                // request was published or a local terminal already owes a Cancel.
                // All removers hold this gate. Grant the remote-winner fallback
                // before removal, after the last reentrant clock sample.
                if (current.Dispatcher is IStreamLocalAbortDispatcher stream && current.RequestPublished &&
                    !deadlineExpired && reason is PendingCallCompletionReason.RemoteStreamComplete or
                        PendingCallCompletionReason.RemoteError)
                    stream.AllowLateAbandonment(current.DispatcherGeneration);

                var exchanged = Interlocked.CompareExchange(ref slot, null, current);
                if (!ReferenceEquals(exchanged, current))
                    continue;

                current.WaitUntilRegistered();
                call = current;
                return true;
            }
        }
    }

    private void CompleteTakenCall(
        PendingCall call,
        PendingCallCompletionReason reason,
        Exception? exception,
        ref ReadOnlySequence<byte> payload,
        IBuiltinWireRetryObserver? retry = null)
    {
        List<Exception>? failures = null;
        DrainTakenCall(call, reason, exception, ref payload, ref failures, retry);
        ThrowTerminalCleanupFailures(failures);
    }

    private static Exception? CreateCompletionException(
        PendingCall call,
        PendingCallCompletionReason reason)
        => reason switch
        {
            PendingCallCompletionReason.UserCancellation => call.CancellationToken.CanBeCanceled
                ? new OperationCanceledException(call.CancellationToken)
                : new OperationCanceledException(),
            PendingCallCompletionReason.DeadlineExceeded => new SharpLinkException(
                SharpLinkErrorCode.DeadlineExceeded,
                "Request deadline exceeded."),
            PendingCallCompletionReason.ConsumerAbandoned => new OperationCanceledException(
                "The response stream consumer stopped before remote completion."),
            PendingCallCompletionReason.ConnectionClosed => new SharpLinkException(
                SharpLinkErrorCode.ConnectionClosed,
                "The owning RPC connection closed."),
            _ => null
        };

    private void ReleaseSlot()
    {
        SharpLinkTelemetry.AddPendingRequests(-1);
        ReleaseCapacity();
    }

    private void ReleaseCapacity()
    {
        var remaining = Interlocked.Decrement(ref _activeSlots);
        if (remaining < 0)
            throw new InvalidOperationException("Pending request capacity accounting underflowed.");

        if (Volatile.Read(ref _waiterCount) != 0)
            SignalSlotAvailable();

        if (remaining == 0)
            _owner.OnPendingCallCapacityIdle();
    }

    private void SignalSlotAvailable()
    {
        if (Volatile.Read(ref _slotAvailableDisposed) != 0)
            return;

        try
        {
            _slotAvailable.Release();
        }
        catch (SemaphoreFullException)
        {
        }
        catch (ObjectDisposedException) when (Volatile.Read(ref _disposed) != 0)
        {
        }
    }

    private void DisposeSlotAvailable()
    {
        if (Interlocked.Exchange(ref _slotAvailableDisposed, 1) != 0)
            return;

        _slotAvailable.Dispose();
    }

    private long NextRequestId()
    {
        var id = Interlocked.Increment(ref _nextId);
        return id != 0 ? id : Interlocked.Increment(ref _nextId);
    }

    private bool TryTakeExpiredCall(
        ref PendingCall? slot,
        PendingCall expected,
        long expectedId,
        out PendingCall? call)
    {
        lock (expected.CompletionGate)
        {
            // A previous timer can fire between slot publication and MarkRegistered.
            // Registration will observe the deadline again. Leave the slot in place
            // instead of claiming it and waiting on the registering thread.
            if (!ReferenceEquals(Volatile.Read(ref slot), expected) ||
                expected.Id != expectedId || !expected.IsRegistered ||
                !TrySampleDeadline(ref slot, expected, expectedId, out var expired) || !expired)
            {
                call = null;
                return false;
            }

            if (!ReferenceEquals(Interlocked.CompareExchange(ref slot, null, expected), expected))
            {
                call = null;
                return false;
            }

            call = expected;
            return true;
        }
    }

    private void ScanExpiredDeadlines()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        Exception? clockFailure = null;
        var slots = Volatile.Read(ref _slots);
        if (slots is null)
        {
            ScanSlotDeadline(ref _inlineSlot, ref clockFailure);
            slots = Volatile.Read(ref _transitionSlots);
        }
        if (slots is not null)
        {
            for (var index = 0; index < slots.Length; index++)
                ScanSlotDeadline(ref slots[index], ref clockFailure);
        }

        // Preserve the first provider failure after giving the other slots their wake-up.
        if (clockFailure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(clockFailure).Throw();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ScanSlotDeadline(ref PendingCall? slot, ref Exception? clockFailure)
    {
        var call = Volatile.Read(ref slot);
        if (call is null)
            return;

        // The authoritative deadline, full ID and removal are still checked
        // together, even if dense storage was published after this read.
        var expectedId = call.Id;
        var deadline = call.Deadline;
        if (deadline.HasValue)
            ScanLiveDeadline(ref slot, call, expectedId, deadline, ref clockFailure);
    }

    private void ScanLiveDeadline(ref PendingCall? slot, PendingCall call, long expectedId,
        RpcDeadline deadline, ref Exception? clockFailure)
    {
        PendingCall? expiredCall = null;
        try
        {
            if (deadline.IsExpired(_timeProvider) &&
                !TryTakeExpiredCall(ref slot, call, expectedId, out expiredCall))
                return;
        }
        catch (Exception failure)
        {
            // A failed sample cannot decide expiry. A reentrant clock may also have replaced the call.
            clockFailure ??= failure;
            if (!call.MatchesSlot(ref slot, expectedId))
                return;
        }

        if (expiredCall is null)
        {
            try { _deadlineScheduler.Observe(deadline); }
            catch (Exception failure)
            {
                clockFailure ??= failure;
                // A failed comparison leaves the previous (possibly later) deadline armed.
                // Retry once after Observe releases its gate, unless the clock replaced this call.
                if (!call.MatchesSlot(ref slot, expectedId))
                    return;
                try { _deadlineScheduler.Observe(deadline); }
                catch { /* Preserve the first failure and continue scanning the other slots. */ }
            }
            return;
        }

        // A timer has no synchronous operation caller to receive notification failures.
        // Report them after releasing the slot, then keep scanning and rearming other calls.
        var emptyPayload = ReadOnlySequence<byte>.Empty;
        List<Exception>? failures = null;
        DrainTakenCall(expiredCall, PendingCallCompletionReason.DeadlineExceeded, null, ref emptyPayload, ref failures);
        if (failures is null)
            return;
        foreach (var failure in failures)
        {
            try { _owner.OnDeadlineCompletionFailed(failure); }
            catch { /* A diagnostic sink cannot interrupt the timer. */ }
        }
    }

    private static SharpLinkException CreateResourceExhaustedException()
        => SharpLinkResourceExhaustion.Create(
            SharpLinkResourceExhaustion.PendingRequestCapacity,
            "Pending request capacity is exhausted (pending_request_capacity).");

    private static SharpLinkException CreateDeadlineExceededException()
        => new(SharpLinkErrorCode.DeadlineExceeded, "Timed out waiting for pending request capacity.");
}

internal readonly record struct PendingRequestLease<T>(long Id, RpcRequestOperation<T> Operation);
