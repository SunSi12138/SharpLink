using System.Runtime.CompilerServices;

namespace SharpLink.Runtime;

internal sealed partial class StreamFlowController
{
    // Cancellation-returning credit acquisition for internal stream producers so
    // deadline/cancel teardown avoids throwing and rethrowing TaskCanceledException
    // across every suspended send stream.
    internal ValueTask<bool> TryAcquireSendCreditAsync(
        long requestId,
        ushort streamId,
        int encodedBytes,
        CancellationToken cancellationToken,
        bool allowSizedCreditSlot = false)
    {
        ValidateEncodedBytes(encodedBytes);
        if (cancellationToken.IsCancellationRequested)
            return ValueTask.FromResult(false);

        var key = new StreamKey(requestId, streamId);
        SendState? state;
        long expectedLease;
        lock (_gate)
        {
            ThrowIfTerminated();
            if (!_sendStates.TryGetValue(key, out state))
            {
                if (_sendStates.Count < _maxConcurrentStreams)
                    state = AddSendState(key);
                else if (_activeSendStreamCount >= _maxConcurrentStreams)
                    throw CreateConcurrentStreamLimitException();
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
                    return ValueTask.FromResult(true);
                }
            }
            expectedLease = state?.Lease ?? 0L;
        }

        return TryAcquireContendedSendCreditAsync(
            key, state, expectedLease, encodedBytes, cancellationToken, allowSizedCreditSlot);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private ValueTask<bool> TryAcquireContendedSendCreditAsync(
        StreamKey key,
        SendState? expectedState,
        long expectedLease,
        int encodedBytes,
        CancellationToken cancellationToken,
        bool allowSizedCreditSlot)
    {
        if (cancellationToken.IsCancellationRequested)
            return ValueTask.FromResult(false);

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
                    return ValueTask.FromResult(true);
                }
            }

            var waitsForStateCapacity = state is null;
            if (waitsForStateCapacity &&
                _pendingSendStateWaiterCount >= MaxPendingSendStateWaiters)
            {
                throw CreatePendingStreamCapacityLimitException();
            }

            var slot = allowSizedCreditSlot && state is { SizedCreditReuseDisabled: false } &&
                !CanReserve(state.Credit, _sendConnectionCredit, encodedBytes)
                ? TryRentSizedCreditSlot(state, key, encodedBytes)
                : null;
            waiter = (CreditWaiter?)slot ?? new CreditWaiter(this, key, encodedBytes, waitsForStateCapacity);
            waiter.ReturnFalseOnCancel = true;
            if (waitsForStateCapacity)
                _pendingSendStateWaiterCount++;
            _waiters.AddLast(waiter);
            ready = AdmitWaiters();
            if (slot is null && state is not null && _waiters.Contains(waiter))
                state.SizedCreditReuseDisabled = true;
        }

        ready.Complete();
        return waiter.WaitResultAsync(cancellationToken);
    }
}
