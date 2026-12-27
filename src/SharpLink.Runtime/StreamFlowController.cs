namespace SharpLink.Runtime;

/// <summary>
/// Coordinates negotiated byte credits for every stream and for the owning connection.
/// The uncontended path is allocation-free; waiters are allocated only after credit is exhausted.
/// </summary>
internal sealed partial class StreamFlowController
{
    private const int MaxPendingSendStateWaiters = 1;
    private const int MaxPooledReceiveStates = 128;
    private const int MaxPooledSendStates = 128;
    private readonly Lock _gate = new();
    private readonly int _streamWindow;
    private readonly int _connectionWindow;
    private readonly int _maxFramePayloadBytes;
    private readonly int _maxConcurrentStreams;
    private readonly int _maxPooledReceiveStates;
    private readonly int _maxPooledSendStates;
    private readonly int _streamUpdateThreshold;
    private readonly int _connectionUpdateThreshold;
    private readonly Dictionary<StreamKey, SendState> _sendStates = [];
    private readonly Dictionary<StreamKey, ReceiveState> _receiveStates = [];
    private CreditWaiterQueue _waiters;
    private Queue<ConsumedCreditUpdate>? _consumedCreditUpdates;
    // Keep pooling controller-local and below the negotiated maximum. At most 128 receive
    // states retain roughly 6 KiB on 64-bit runtimes, rather than retaining every idle stream.
    private ReceiveState? _pooledReceiveStates;
    // The head is the hot slot; count only nodes after it so single-state churn avoids counter writes.
    private int _pooledReceiveStateOverflowCount;
    // Send states carry a lease because the object identity is used to detect stream replacement
    // between the initial send-credit probe and the contended re-entry. Pooling therefore requires
    // a generation that changes on every rent so a recycled object cannot satisfy an old holder.
    private SendState? _pooledSendStates;
    private int _pooledSendStateOverflowCount;
    private long _sendStateLeaseCounter;
    // Completed states can remain as tombstones until their final in-flight credit arrives.
    // The active count distinguishes hard live-stream exhaustion from tombstone pressure;
    // the state dictionary itself remains bounded by the negotiated stream limit.
    private int _activeSendStreamCount;
    private int _pendingSendStateWaiterCount;
    private long _sendConnectionCredit;
    private long _receiveConnectionCredit;
    private long _pendingConnectionConsumed;
    private Exception? _terminalException;

    public StreamFlowController(
        int streamWindow,
        int connectionWindow,
        int maxFramePayloadBytes,
        int maxConcurrentStreams = 1024)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(streamWindow);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(connectionWindow);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxFramePayloadBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxConcurrentStreams);
        if (connectionWindow < streamWindow)
            throw new ArgumentException("The connection window cannot be smaller than the stream window.");

        _streamWindow = streamWindow;
        _connectionWindow = connectionWindow;
        _maxFramePayloadBytes = maxFramePayloadBytes;
        _maxConcurrentStreams = maxConcurrentStreams;
        _maxPooledReceiveStates = Math.Min(maxConcurrentStreams, MaxPooledReceiveStates);
        _maxPooledSendStates = Math.Min(maxConcurrentStreams, MaxPooledSendStates);
        _streamUpdateThreshold = Math.Max(1, streamWindow / 2);
        _connectionUpdateThreshold = Math.Max(1, connectionWindow / 2);
        _sendConnectionCredit = connectionWindow;
        _receiveConnectionCredit = connectionWindow;
    }

    /// <summary>
    /// Tries to reserve send credit without allocating or joining the waiter queue.
    /// Returns false when the caller must enter the ordered asynchronous admission path.
    /// </summary>
    public bool TryAcquireSendCredit(long requestId, ushort streamId, int encodedBytes)
    {
        ValidateEncodedBytes(encodedBytes);
        var key = new StreamKey(requestId, streamId);
        SendState? state;
        lock (_gate)
        {
            ThrowIfTerminated();
            if (!_sendStates.TryGetValue(key, out state))
            {
                // Do not publish a send state for a probe that cannot reserve synchronously.
                // The caller may subsequently be rejected by pre-credit byte admission; leaving
                // an unused state here would consume concurrent-stream capacity without a send.
                if (_waiters.Count != 0 || !HasConnectionCredit(_sendConnectionCredit, encodedBytes))
                    return false;

                if (_sendStates.Count < _maxConcurrentStreams)
                {
                    state = AddSendState(key);
                }
                else if (_activeSendStreamCount >= _maxConcurrentStreams)
                {
                    throw CreateConcurrentStreamLimitException();
                }
                else
                {
                    return false;
                }
            }

            if (state.AbortException is { } abortException)
                throw abortException;
            if (state.Completed)
                throw CreateStreamClosedException();
            if (_waiters.Count != 0 || !CanReserve(state.Credit, _sendConnectionCredit, encodedBytes))
                return false;

            Reserve(state, encodedBytes);
            return true;
        }
    }

    public ValueTask AcquireSendCreditAsync(
        long requestId,
        ushort streamId,
        int encodedBytes,
        CancellationToken cancellationToken,
        bool allowSizedCreditSlot = false)
        => AcquireSendCreditAsync(requestId, streamId, encodedBytes, cancellationToken, allowSizedCreditSlot, null);

    internal ValueTask AcquireSendCreditAsync(
        long requestId,
        ushort streamId,
        int encodedBytes,
        CancellationToken cancellationToken,
        bool allowSizedCreditSlot,
        IGeneratedOutputCreditRegistration? outputRegistration)
    {
        var waiter = AcquireSendCredit(requestId, streamId, encodedBytes, cancellationToken,
            allowSizedCreditSlot, outputRegistration, returnOnCancel: false, out _);
        return waiter is null ? ValueTask.CompletedTask : waiter.WaitAsync(cancellationToken);
    }

    // Only an owning producer can translate cancellation to an early exit.
    // Admission, stream failure and connection failure still settle in queue order.
    internal ValueTask<bool> TryAcquireSendCreditAsync(
        long requestId, ushort streamId, int encodedBytes, CancellationToken cancellationToken,
        bool allowSizedCreditSlot = false)
    {
        var waiter = AcquireSendCredit(requestId, streamId, encodedBytes, cancellationToken,
            allowSizedCreditSlot, null, returnOnCancel: true, out var granted);
        return waiter is null ? ValueTask.FromResult(granted) : waiter.WaitResultAsync(cancellationToken);
    }

    private CreditWaiter? AcquireSendCredit(
        long requestId, ushort streamId, int encodedBytes, CancellationToken cancellationToken,
        bool allowSizedCreditSlot, IGeneratedOutputCreditRegistration? outputRegistration,
        bool returnOnCancel, out bool granted)
    {
        ValidateEncodedBytes(encodedBytes);
        granted = false;
        if (cancellationToken.IsCancellationRequested)
        {
            if (returnOnCancel)
                return null;
            cancellationToken.ThrowIfCancellationRequested();
        }

        var key = new StreamKey(requestId, streamId);
        SendState? state;
        long expectedLease;
        lock (_gate)
        {
            ThrowIfTerminated();
            if (!_sendStates.TryGetValue(key, out state))
            {
                if (_sendStates.Count < _maxConcurrentStreams)
                {
                    state = AddSendState(key);
                }
                else if (_activeSendStreamCount >= _maxConcurrentStreams)
                {
                    throw CreateConcurrentStreamLimitException();
                }
            }
            if (state is not null)
            {
                if (state.AbortException is { } abortException)
                    throw abortException;
                if (state.Completed)
                    throw CreateStreamClosedException();
                if (_waiters.Count == 0 && CanReserve(state.Credit, _sendConnectionCredit, encodedBytes))
                {
                    Reserve(state, encodedBytes);
                    granted = true;
                    return null;
                }
            }
            expectedLease = state?.Lease ?? 0L;
        }

        return AcquireContendedSendCreditAsync(
            key, state, expectedLease, encodedBytes, cancellationToken, allowSizedCreditSlot, outputRegistration,
            returnOnCancel, out granted);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private CreditWaiter? AcquireContendedSendCreditAsync(
        StreamKey key,
        SendState? expectedState,
        long expectedLease,
        int encodedBytes,
        CancellationToken cancellationToken,
        bool allowSizedCreditSlot,
        IGeneratedOutputCreditRegistration? outputRegistration,
        bool returnOnCancel,
        out bool granted)
    {
        granted = false;
        if (cancellationToken.IsCancellationRequested)
        {
            if (returnOnCancel)
                return null;
            cancellationToken.ThrowIfCancellationRequested();
        }
        // Taking a call lease can acquire another lock. Only resolve it after the
        // fast grant misses and before rechecking this direction under the flow gate.
        if (outputRegistration is not null)
        {
            allowSizedCreditSlot = outputRegistration.IsStaticRegistration;
            cancellationToken.ThrowIfCancellationRequested();
        }
        CreditWaiter waiter;
        CreditCompletionBatch ready;
        lock (_gate)
        {
            ThrowIfTerminated();
            SendState? state = null;
            if (_sendStates.TryGetValue(key, out var existingState))
            {
                if (expectedState is not null &&
                    (!ReferenceEquals(existingState, expectedState) ||
                     existingState.Lease != expectedLease))
                    throw CreateStreamClosedException();
                state = existingState;
            }
            else if (expectedState is not null)
            {
                throw CreateStreamClosedException();
            }
            else if (_sendStates.Count < _maxConcurrentStreams)
            {
                state = AddSendState(key);
            }

            if (state is not null)
            {
                if (state.AbortException is { } abortException)
                    throw abortException;
                if (state.Completed)
                    throw CreateStreamClosedException();
                if (CanReserve(state.Credit, _sendConnectionCredit, encodedBytes) &&
                    (_waiters.Count == 0 || (allowSizedCreditSlot && AllPredecessorsBlockedOnOtherStreams(key))))
                {
                    Reserve(state, encodedBytes);
                    granted = true;
                    return null;
                }
            }

            var waitsForStateCapacity = state is null;
            if (waitsForStateCapacity &&
                _pendingSendStateWaiterCount >= MaxPendingSendStateWaiters)
            {
                throw CreatePendingStreamCapacityLimitException();
            }

            // Older waiters can force an enqueue that AdmitWaiters settles in this same
            // lock. Only rent a slot when the existing windows prove it cannot grant yet.
            var slot = allowSizedCreditSlot && state is { SizedCreditReuseDisabled: false } &&
                !CanReserve(state.Credit, _sendConnectionCredit, encodedBytes)
                ? TryRentSizedCreditSlot(state, key, encodedBytes)
                : null;
            waiter = (CreditWaiter?)slot ?? new CreditWaiter(this, key, encodedBytes, waitsForStateCapacity);
            waiter.ReturnFalseOnCancel = returnOnCancel;
            if (waitsForStateCapacity)
                _pendingSendStateWaiterCount++;
            _waiters.AddLast(waiter);
            ready = AdmitWaiters();
            // A live Task can be consumed independently. Do not resume pooling in this
            // direction while that consumption could still overlap a future wait.
            if (slot is null && state is not null && _waiters.Contains(waiter))
                state.SizedCreditReuseDisabled = true;
        }

        ready.Complete();
        return waiter;
    }

    public void ApplyWindowUpdate(long requestId, ushort streamId, int credit)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(credit);
        CreditCompletionBatch ready;
        lock (_gate)
        {
            ThrowIfTerminated();
            var key = new StreamKey(requestId, streamId);
            if (!_sendStates.TryGetValue(key, out var state))
            {
                // A late credit return for a stream whose send state has
                // already been removed (completed and fully credited) is a
                // benign wire race, not a protocol violation: the peer may
                // return credit for frames it drained after the stream
                // finished. The credit is obsolete and is discarded.
                return;
            }

            // A late/duplicate WindowUpdate can exceed this stream's outstanding
            // debt after abort/retirement refunded its send credit. Discard the
            // excess instead of granting phantom connection credit to other streams.
            var updatedStreamCredit = Math.Min(checked(state.Credit + credit), _streamWindow);
            var returnedCredit = updatedStreamCredit - state.Credit;
            var updatedConnectionCredit = Math.Min(
                checked(_sendConnectionCredit + returnedCredit), _connectionWindow);

            state.Credit = updatedStreamCredit;
            _sendConnectionCredit = updatedConnectionCredit;
            if (state.Completed && state.Credit == _streamWindow)
                RemoveSendState(key, state);
            ready = AdmitWaiters();
        }

        ready.Complete();
    }

    public void ReturnUnsentCredit(long requestId, ushort streamId, int credit)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(credit);
        CreditCompletionBatch ready;
        lock (_gate)
        {
            if (_terminalException is not null)
                return;
            var key = new StreamKey(requestId, streamId);
            if (!_sendStates.TryGetValue(key, out var state) || state.CreditRefundedByAbort)
                return;

            var updatedStreamCredit = checked(state.Credit + credit);
            var updatedConnectionCredit = checked(_sendConnectionCredit + credit);
            if (updatedStreamCredit > _streamWindow || updatedConnectionCredit > _connectionWindow)
            {
                throw new InvalidOperationException(
                    "Unsent stream credit was returned more than once.");
            }

            state.Credit = updatedStreamCredit;
            _sendConnectionCredit = updatedConnectionCredit;
            if (state.Completed && state.Credit == _streamWindow)
                RemoveSendState(key, state);
            ready = AdmitWaiters();
        }

        ready.Complete();
    }

    public void CompleteSendStream(long requestId, ushort streamId, Exception? exception = null)
    {
        CreditCompletionBatch rejected = default;
        CreditCompletionBatch ready;
        lock (_gate)
        {
            var key = new StreamKey(requestId, streamId);
            if (_sendStates.TryGetValue(key, out var state))
            {
                if (!state.Completed)
                    _activeSendStreamCount--;
                if (state.AbortException is not null)
                {
                    state.Completed = true;
                }
                else
                {
                    state.Completed = true;
                    state.AbortException = exception;
                }
                DropSizedCreditSlot(state);
                // The receiver may already have consumed bytes and have a WindowUpdate in
                // flight. Keep the terminal state until all outstanding credit is returned;
                // deleting it here would turn that valid late update into ProtocolViolation.
                if (state.Credit == _streamWindow)
                    RemoveSendState(key, state);
            }

            var waiter = _waiters.First;
            while (waiter is not null)
            {
                var next = waiter.Next;
                if (waiter.Key == key)
                {
                    RemoveWaiter(waiter);
                    rejected.Add(waiter);
                }
                waiter = next;
            }
            ready = AdmitWaiters();
        }

        if (!rejected.IsEmpty)
            rejected.Complete(exception ?? CreateStreamClosedException());
        ready.Complete();
    }

    public void AbortSendStreams(long requestId, Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        AbortSendStreams(requestId, exception, default);
    }

    // A remote Cancel may belong to a unary call and have no stream to fault.
    public void AbortSendStreams(long requestId, ProtocolV2CancelReason cancelReason)
        => AbortSendStreams(requestId, exception: null, cancelReason);

    private void AbortSendStreams(long requestId, Exception? exception, ProtocolV2CancelReason cancelReason)
    {
        List<StreamKey>? removedKeys = null;
        CreditCompletionBatch rejected = default;
        CreditCompletionBatch ready;
        lock (_gate)
        {
            foreach (var pair in _sendStates)
            {
                if (pair.Key.RequestId != requestId)
                    continue;
                exception ??= CreateRemoteCancellationException(cancelReason);
                var state = pair.Value;
                DropSizedCreditSlot(state);
                _sendConnectionCredit = checked(
                    _sendConnectionCredit + (_streamWindow - state.Credit));
                state.Credit = _streamWindow;
                state.CreditRefundedByAbort = true;
                state.AbortException = exception;
                if (state.Completed)
                    (removedKeys ??= []).Add(pair.Key);
            }
            if (removedKeys is not null)
            {
                for (var index = 0; index < removedKeys.Count; index++)
                    _sendStates.Remove(removedKeys[index]);
            }

            var waiter = _waiters.First;
            while (waiter is not null)
            {
                var next = waiter.Next;
                if (waiter.Key.RequestId == requestId)
                {
                    exception ??= CreateRemoteCancellationException(cancelReason);
                    RemoveWaiter(waiter);
                    waiter.Rejection = exception;
                    rejected.Add(waiter);
                }
                waiter = next;
            }
            ready = AdmitWaiters();
        }

        rejected.Complete();
        ready.Complete();
    }

    public void Complete(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        CreditCompletionBatch waiters = default;
        lock (_gate)
        {
            if (_terminalException is not null)
                return;
            _terminalException = exception;
            while (_waiters.First is { } waiter)
            {
                RemoveWaiter(waiter);
                waiters.Add(waiter);
            }
            Debug.Assert(_pendingSendStateWaiterCount == 0);
            ClearSizedCreditSlots();
            _sendStates.Clear();
            ClearPooledSendStates();
            _activeSendStreamCount = 0;
            foreach (var state in _receiveStates.Values)
                state.Clear();
            _receiveStates.Clear();
            ClearPooledReceiveStates();
            _consumedCreditUpdates?.Clear();
            _consumedCreditUpdates = null;
        }

        waiters.Complete(exception);
    }

    internal long SendConnectionCredit
    {
        get
        {
            lock (_gate)
                return _sendConnectionCredit;
        }
    }

    internal int ActiveSendStreamCount
    {
        get
        {
            lock (_gate)
                return _activeSendStreamCount;
        }
    }

    internal int RetainedSendStreamCount
    {
        get
        {
            lock (_gate)
                return _sendStates.Count;
        }
    }

    internal int PendingSendCreditWaiterCount
    {
        get
        {
            lock (_gate)
                return _waiters.Count;
        }
    }

    private SendState AddSendState(StreamKey key)
    {
        var state = RentSendState();
        _sendStates.Add(key, state);
        _activeSendStreamCount++;
        return state;
    }

    private SendState RentSendState()
    {
        var state = _pooledSendStates;
        if (state is null)
        {
            state = new SendState(_streamWindow);
        }
        else
        {
            var next = state.Next;
            _pooledSendStates = next;
            if (next is not null)
            {
                Debug.Assert(_pooledSendStateOverflowCount > 0);
                _pooledSendStateOverflowCount--;
            }
            else
            {
                Debug.Assert(_pooledSendStateOverflowCount == 0);
            }

            state.Next = null;
            state.Credit = _streamWindow;
            state.Completed = false;
            state.CreditRefundedByAbort = false;
            state.SizedCreditReuseDisabled = false;
        }

        state.Lease = ++_sendStateLeaseCounter;
        return state;
    }

    private void RemoveSendState(StreamKey key, SendState state)
    {
        if (_sendStates.Remove(key))
            ReturnSendState(state);
    }

    private void ReturnSendState(SendState state)
    {
        Debug.Assert(state.Completed);
        Debug.Assert(state.Credit == _streamWindow);
        Debug.Assert(state.Next is null && state.SizedCreditSlot is null);
        state.AbortException = null; // Release the completed stream's exception graph before pooling.
        var pooledState = _pooledSendStates;
        if (pooledState is null)
        {
            Debug.Assert(_pooledSendStateOverflowCount == 0);
            _pooledSendStates = state;
            return;
        }

        if (_pooledSendStateOverflowCount >= _maxPooledSendStates - 1)
            return;

        state.Next = pooledState;
        _pooledSendStates = state;
        _pooledSendStateOverflowCount++;
    }

    private void ClearPooledSendStates()
    {
        var state = _pooledSendStates;
        _pooledSendStates = null;
        _pooledSendStateOverflowCount = 0;
        while (state is not null)
        {
            var next = state.Next;
            state.Next = null;
            state = next;
        }
    }

    private ReceiveState RentReceiveState()
    {
        var state = _pooledReceiveStates;
        if (state is null)
            return new ReceiveState(_streamWindow);

        Debug.Assert(state.Credit == _streamWindow);
        Debug.Assert(state.PendingConsumed == 0);
        Debug.Assert(state.Completed);
        var next = state.Next;
        _pooledReceiveStates = next;
        if (next is not null)
        {
            Debug.Assert(_pooledReceiveStateOverflowCount > 0);
            _pooledReceiveStateOverflowCount--;
            state.Next = null;
        }
        else
        {
            Debug.Assert(_pooledReceiveStateOverflowCount == 0);
        }

        state.Completed = false;
        return state;
    }

    private void RemoveReceiveState(StreamKey key, ReceiveState state)
    {
        if (_receiveStates.Remove(key))
            ReturnReceiveState(state);
    }

    private void ReturnReceiveState(ReceiveState state)
    {
        Debug.Assert(state.Credit == _streamWindow);
        Debug.Assert(state.PendingConsumed == 0);
        Debug.Assert(state.Completed);
        Debug.Assert(state.Next is null);
        var pooledState = _pooledReceiveStates;
        if (pooledState is null)
        {
            Debug.Assert(_pooledReceiveStateOverflowCount == 0);
            _pooledReceiveStates = state;
            return;
        }

        if (_pooledReceiveStateOverflowCount >= _maxPooledReceiveStates - 1)
            return;

        state.Next = pooledState;
        _pooledReceiveStates = state;
        _pooledReceiveStateOverflowCount++;
    }

    private void ClearPooledReceiveStates()
    {
        var state = _pooledReceiveStates;
        _pooledReceiveStates = null;
        _pooledReceiveStateOverflowCount = 0;
        while (state is not null)
        {
            var next = state.Next;
            state.Clear();
            state = next;
        }
    }

    private bool CanReserve(long streamCredit, long connectionCredit, int encodedBytes)
    {
        var streamAvailable = encodedBytes <= streamCredit ||
            (encodedBytes > _streamWindow && streamCredit == _streamWindow);
        var connectionAvailable = encodedBytes <= connectionCredit ||
            (encodedBytes > _connectionWindow && connectionCredit == _connectionWindow);
        return streamAvailable && connectionAvailable;
    }

    private void Reserve(SendState state, int encodedBytes)
    {
        state.Credit -= encodedBytes;
        _sendConnectionCredit -= encodedBytes;
    }

    private CreditCompletionBatch AdmitWaiters()
    {
        CreditCompletionBatch ready = default;
        var waiter = _waiters.First;
        while (waiter is not null)
        {
            var next = waiter.Next;
            SendState? state = null;
            if (!_sendStates.TryGetValue(waiter.Key, out state))
            {
                if (!waiter.CanCreateState)
                {
                    RemoveWaiter(waiter);
                    waiter.Rejection = CreateStreamClosedException();
                    ready.Add(waiter);
                    waiter = next;
                    continue;
                }
                if (_sendStates.Count >= _maxConcurrentStreams)
                {
                    waiter = next;
                    continue;
                }
                state = AddSendState(waiter.Key);
            }
            if (waiter.CanCreateState)
                state.SizedCreditReuseDisabled = true; // State admission already has a Task receipt.
            ReleasePendingSendStateWaiter(waiter);
            if (state.Completed || state.AbortException is not null)
            {
                RemoveWaiter(waiter);
                waiter.Rejection = state.AbortException ?? CreateStreamClosedException();
                ready.Add(waiter);
                waiter = next;
                continue;
            }
            if (!HasConnectionCredit(_sendConnectionCredit, waiter.EncodedBytes))
                break;
            if (!HasStreamCredit(state.Credit, waiter.EncodedBytes))
            {
                waiter = next;
                continue;
            }

            Reserve(state, waiter.EncodedBytes);
            RemoveWaiter(waiter);
            ready.Add(waiter);
            waiter = next;
        }
        return ready;
    }

    private bool HasStreamCredit(long credit, int encodedBytes)
        => encodedBytes <= credit || (encodedBytes > _streamWindow && credit == _streamWindow);

    private bool HasConnectionCredit(long credit, int encodedBytes)
        => encodedBytes <= credit || (encodedBytes > _connectionWindow && credit == _connectionWindow);

    private int TakePendingCredit(ReceiveState state)
    {
        var delta = state.PendingConsumed;
        if (delta == 0)
            return 0;
        state.PendingConsumed = 0;
        _pendingConnectionConsumed -= delta;
        return checked((int)delta);
    }

    private int FlushPendingConnectionCredit(StreamKey currentKey)
    {
        var currentCredit = 0;
        List<StreamKey>? completed = null;
        foreach (var pair in _receiveStates)
        {
            var state = pair.Value;
            var credit = TakePendingCredit(state);
            if (credit != 0)
            {
                if (pair.Key == currentKey)
                    currentCredit = credit;
                else
                    (_consumedCreditUpdates ??= new Queue<ConsumedCreditUpdate>())
                        .Enqueue(new ConsumedCreditUpdate(pair.Key, credit));
            }
            if (state.Completed && state.Credit == _streamWindow)
                (completed ??= []).Add(pair.Key);
        }

        if (completed is not null)
        {
            for (var index = 0; index < completed.Count; index++)
            {
                var key = completed[index];
                if (_receiveStates.TryGetValue(key, out var state))
                    RemoveReceiveState(key, state);
            }
        }

        return currentCredit;
    }

    private void CancelWaiter(CreditWaiter waiter, CancellationToken cancellationToken)
    {
        CreditCompletionBatch ready;
        lock (_gate)
        {
            if (!_waiters.Contains(waiter))
                return;
            RemoveWaiter(waiter);
            ready = AdmitWaiters();
        }
        waiter.CompleteCanceled(cancellationToken);
        ready.Complete();
    }

    private void ValidateEncodedBytes(int encodedBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(encodedBytes);
        if (encodedBytes > _maxFramePayloadBytes - sizeof(ushort))
        {
            throw new SharpLinkException(
                SharpLinkErrorCode.ResourceExhausted,
                $"Encoded stream item exceeds the {_maxFramePayloadBytes}-byte frame limit.");
        }
    }

    private void ThrowIfTerminated()
    {
        if (_terminalException is { } exception)
            throw exception;
    }

    private static SharpLinkException Violation(string message)
        => new SharpLinkProtocolViolationException(ProtocolViolationReason.MalformedFrame, message);

    private static SharpLinkException CreateStreamClosedException()
        => new(SharpLinkErrorCode.ConnectionClosed, "The stream is closed.");

    private static SharpLinkException CreateRemoteCancellationException(ProtocolV2CancelReason reason)
        => reason switch
        {
            ProtocolV2CancelReason.DeadlineExceeded => new SharpLinkException(
                SharpLinkErrorCode.DeadlineExceeded,
                "Remote RPC deadline exceeded."),
            ProtocolV2CancelReason.ConsumerAbandoned => new SharpLinkException(
                SharpLinkErrorCode.Cancelled,
                "Remote consumer abandoned the RPC stream."),
            _ => new SharpLinkException(
                SharpLinkErrorCode.Cancelled,
                "Remote caller cancelled the RPC stream.")
        };

    private static SharpLinkException CreatePendingStreamCapacityLimitException()
        => new(
            SharpLinkErrorCode.ResourceExhausted,
            "The session is already waiting for completed stream capacity to be released.");

    private SharpLinkException CreateConcurrentStreamLimitException()
        => new(
            SharpLinkErrorCode.ResourceExhausted,
            $"The session already owns {_maxConcurrentStreams} active flow-controlled streams.");

    private void RemoveWaiter(CreditWaiter waiter)
    {
        _waiters.Remove(waiter);
        ReleasePendingSendStateWaiter(waiter);
    }

    private void ReleasePendingSendStateWaiter(CreditWaiter waiter)
    {
        if (!waiter.CanCreateState)
            return;
        waiter.CanCreateState = false;
        _pendingSendStateWaiterCount--;
    }

    private readonly record struct StreamKey(long RequestId, ushort StreamId);

    private readonly record struct ConsumedCreditUpdate(StreamKey Key, int Credit);

    private sealed class SendState(long initialCredit)
    {
        public long Credit = initialCredit;
        public bool Completed;
        public Exception? AbortException;
        public bool CreditRefundedByAbort;
        public long Lease;
        public SendState? Next;
        public SizedCreditWaiter? SizedCreditSlot;
        public bool SizedCreditReuseDisabled;
    }

    private sealed class ReceiveState(long initialCredit)
    {
        public long Credit = initialCredit;
        public long PendingConsumed;
        public bool Completed;
        public ReceiveState? Next;

        public void Clear()
        {
            Credit = 0;
            PendingConsumed = 0;
            Completed = false;
            Next = null;
        }
    }
}
