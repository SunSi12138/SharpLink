namespace SharpLink.Runtime;

internal sealed partial class StreamFlowController
{
    public void AcceptReceived(long requestId, ushort streamId, int encodedBytes)
    {
        ValidateEncodedBytes(encodedBytes);
        lock (_gate)
        {
            ThrowIfTerminated();
            var key = new StreamKey(requestId, streamId);
            if (!_receiveStates.TryGetValue(key, out var state))
            {
                if (_receiveStates.Count >= _maxConcurrentStreams)
                    throw Violation("The peer exceeded the negotiated concurrent stream limit.");
                state = RentReceiveState();
                _receiveStates.Add(key, state);
            }

            if (!CanReserve(state.Credit, _receiveConnectionCredit, encodedBytes))
                throw Violation("StreamData exceeds the negotiated receive window.");
            state.Credit -= encodedBytes;
            _receiveConnectionCredit -= encodedBytes;
        }
    }

    // A frame that never enters a receiver route has no retained bytes. Check the
    // same window admission, but do not create or change a receive stream to refund it.
    internal void ValidateDiscardedReceive(long requestId, ushort streamId, int encodedBytes)
    {
        ValidateEncodedBytes(encodedBytes);
        lock (_gate)
        {
            ThrowIfTerminated();
            var credit = _receiveStates.TryGetValue(new StreamKey(requestId, streamId), out var state)
                ? state.Credit
                : _streamWindow;
            if (!CanReserve(credit, _receiveConnectionCredit, encodedBytes))
                throw Violation("Discarded StreamData exceeds the negotiated receive window.");
        }
    }

    /// <summary>Returns a non-zero credit delta when a WindowUpdate should be emitted.</summary>
    public int RecordConsumed(long requestId, ushort streamId, int encodedBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(encodedBytes);
        lock (_gate)
        {
            if (_terminalException is not null)
                return 0;
            var key = new StreamKey(requestId, streamId);
            if (!_receiveStates.TryGetValue(key, out var state))
                return 0;

            var streamCredit = checked(state.Credit + encodedBytes);
            var connectionCredit = checked(_receiveConnectionCredit + encodedBytes);
            if (streamCredit > _streamWindow || connectionCredit > _connectionWindow)
            {
                throw Violation(
                    $"Consumed stream bytes exceed outstanding credit " +
                    $"(request={requestId}, stream={streamId}, bytes={encodedBytes}, " +
                    $"streamCredit={state.Credit}/{_streamWindow}, " +
                    $"connectionCredit={_receiveConnectionCredit}/{_connectionWindow}).");
            }

            state.Credit = streamCredit;
            _receiveConnectionCredit = connectionCredit;
            state.PendingConsumed = checked(state.PendingConsumed + encodedBytes);
            _pendingConnectionConsumed = checked(_pendingConnectionConsumed + encodedBytes);
            if (state.Completed)
            {
                var completedDelta = TakePendingCredit(state);
                if (state.Credit == _streamWindow)
                    RemoveReceiveState(key, state);
                return completedDelta;
            }
            if (state.PendingConsumed >= _streamUpdateThreshold)
                return TakePendingCredit(state);
            if (_pendingConnectionConsumed < _connectionUpdateThreshold)
                return 0;

            return FlushPendingConnectionCredit(key);
        }
    }

    public bool TryTakeConsumedCreditUpdate(out long requestId, out ushort streamId, out int credit)
    {
        // Connection-threshold flushes are rare. Avoid taking the flow-control gate after every
        // ordinary stream item when there are no cross-stream updates to drain.
        if (!Volatile.Read(ref _creditUpdatesPending))
        {
            requestId = 0;
            streamId = 0;
            credit = 0;
            return false;
        }

        lock (_gate)
        {
            var updates = _consumedCreditUpdates;
            if (updates is null || !updates.TryDequeue(out var update))
            {
                requestId = 0;
                streamId = 0;
                credit = 0;
                return false;
            }

            requestId = update.Key.RequestId;
            streamId = update.Key.StreamId;
            credit = update.Credit;
            if (updates.Count == 0)
            {
                Volatile.Write(ref _creditUpdatesPending, false);
                // Reuse a small warm queue. A large fan-out burst must not
                // leave its backing array attached to the connection.
                if (updates.EnsureCapacity(0) > MaxRetainedCreditUpdates)
                    _consumedCreditUpdates = null;
            }
            return true;
        }
    }

    public int FlushConsumed(long requestId, ushort streamId)
    {
        lock (_gate)
        {
            var key = new StreamKey(requestId, streamId);
            if (_terminalException is not null ||
                !_receiveStates.TryGetValue(key, out var state))
            {
                return 0;
            }
            state.Completed = true;
            var delta = TakePendingCredit(state);
            if (state.Credit == _streamWindow)
                RemoveReceiveState(key, state);
            return delta;
        }
    }

    internal int RetainedReceiveStreamCount
    {
        get
        {
            lock (_gate)
                return _receiveStates.Count;
        }
    }

    private const int MaxRetainedCreditUpdates = 16;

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
        foreach (var pair in _receiveStates)
        {
            var state = pair.Value;
            var credit = TakePendingCredit(state);
            if (credit != 0)
            {
                if (pair.Key == currentKey)
                    currentCredit = credit;
                else
                {
                    // Snapshot the key and amount before receive state reuse.
                    var updates = _consumedCreditUpdates ??= new Queue<ConsumedCreditUpdate>();
                    updates.Enqueue(new ConsumedCreditUpdate(pair.Key, credit));
                    if (updates.Count == 1)
                        Volatile.Write(ref _creditUpdatesPending, true);
                }
            }
            // FlushConsumed and the final RecordConsumed remove completed
            // streams under this same gate as soon as their debt reaches zero.
            Debug.Assert(!state.Completed || state.Credit != _streamWindow);
        }

        return currentCredit;
    }
}
