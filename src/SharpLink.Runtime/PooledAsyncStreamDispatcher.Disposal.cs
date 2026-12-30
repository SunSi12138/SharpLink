namespace SharpLink.Runtime;

internal sealed partial class PooledAsyncStreamDispatcher<T>
{
    // The winner owns the credit callback through its return. Disposal need not
    // join an owner already draining the buffer (the owner holds a dispatch lease).
    // In the opposite direction the owner must join before publishing Cancel.
    private void DrainLocalAbortBufferOnDispose()
    {
        if (Volatile.Read(ref _localAbortBufferRetired) != 0 || IsEmpty())
            return;

        // Only the disposing consumer can install this join. Publish it before
        // transferring ownership so a late cancellation can always find it.
        var completion = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiters = GetTerminalWaiters();
        waiters.DisposalCredit = completion.Task;
        if (Interlocked.CompareExchange(ref _localAbortBufferRetired, DisposalDrainsBuffer, 0) != 0)
            return;
        try
        {
            DrainLocalAbortBuffer();
            completion.SetResult(null);
        }
        catch (Exception failure)
        {
            completion.SetResult(failure);
            throw;
        }
    }

    private void DrainLocalAbortBuffer()
    {
        // Both entry points have closed delivery and waited for its last credit callback.
        var discardedBytes = 0;
        while (TryDequeueCore(out _, out var encodedByteCount))
            discardedBytes = checked(discardedBytes + encodedByteCount);
        if (discardedBytes != 0)
        {
            if (_dispatchState is PreAdmissionStreamDispatcher ||
                Volatile.Read(ref _consumerTerminal) == ConsumerTerminalLocalReceiveFailure)
                NotifyBytesConsumed(discardedBytes);
            else
                _localAbortBytesConsumed?.Invoke(_localAbortRequestId, _localAbortStreamId, discardedBytes);
        }

        _localAbortBytesConsumed = null;
        _localAbortRequestId = 0;
        _localAbortStreamId = 0;
    }

    private bool TryClaimLocalAbort(Exception? exception)
    {
        // The local terminal and one user-visible buffered delivery arbitrate the same state.
        // If delivery already owns the boundary, let that single item finish publishing Current
        // and receive credit; only then may the local terminal close every later delivery.
        var spinner = new SpinWait();
        while (true)
        {
            var state = Volatile.Read(ref _localAbortDeliveryState);
            if ((state & (LocalAbortClaimed | DeliveryClosed)) != 0)
                return false;
            if ((state & LocalAbortDelivery) != 0)
            {
                spinner.SpinOnce();
                continue;
            }
            if (Interlocked.CompareExchange(
                    ref _localAbortDeliveryState,
                    LocalAbortClaimed,
                    0) == 0)
            {
                break;
            }
        }

        // Publish a complete credit snapshot before Dispose can see the abort.
        _localAbortBytesConsumed = _bytesConsumed;
        _localAbortRequestId = _flowControlRequestId;
        _localAbortStreamId = _flowControlStreamId;
        if (Interlocked.CompareExchange(
                ref _consumerTerminal,
                ConsumerTerminalLocalAbort,
                0) == 0)
        {
            _error = exception;
            Volatile.Write(ref _completed, true);
            return true;
        }

        _localAbortBytesConsumed = null;
        _localAbortRequestId = 0;
        _localAbortStreamId = 0;
        ClearLocalAbortClaim();
        return false;
    }

    private void ClearLocalAbortClaim()
    {
        while (true)
        {
            var state = Volatile.Read(ref _localAbortDeliveryState);
            if ((state & LocalAbortClaimed) == 0)
                return;
            if (Interlocked.CompareExchange(
                    ref _localAbortDeliveryState,
                    state & ~LocalAbortClaimed,
                    state) == state)
            {
                return;
            }
        }
    }

    private bool TryAcquireLocalAbortDelivery()
    {
        // A client response stream can have data buffered before its logical deadline. Submit
        // each actual consumer-delivery boundary to the owning pending call before acquiring the
        // dequeue claim, so an expired call publishes DeadlineExceeded even when its timer
        // callback has not run. The callback target also owns normal remote terminal publication;
        // if another thread already removed the pending slot, wait for that terminal to become
        // visible and only preempt delivery when it is the stronger local-abort terminal.
        if (_consumerAbandonedAsync?.Target is IStreamConsumerDeliveryGate deliveryGate &&
            !deliveryGate.TryAcceptStreamDelivery(_consumerAbandonedRequestId))
        {
            var terminalSpinner = new SpinWait();
            var terminal = Volatile.Read(ref _consumerTerminal);
            while (terminal == 0)
            {
                terminalSpinner.SpinOnce();
                terminal = Volatile.Read(ref _consumerTerminal);
            }
            if (terminal == ConsumerTerminalLocalAbort && Volatile.Read(ref _completed))
                return false;
        }

        var spinner = new SpinWait();
        while (true)
        {
            var state = Volatile.Read(ref _localAbortDeliveryState);
            if ((state & (LocalAbortClaimed | DeliveryClosed)) != 0)
            {
                if ((state & DeliveryClosed) != 0)
                    return false;
                // A claimant that later loses to a peer terminal or consumer disposal clears
                // the bit again. Only treat the boundary as closed after the winning local
                // terminal has published its error/completed state.
                if (Volatile.Read(ref _consumerTerminal) == ConsumerTerminalLocalAbort &&
                    Volatile.Read(ref _completed))
                {
                    return false;
                }
                spinner.SpinOnce();
                continue;
            }
            if ((state & LocalAbortDelivery) != 0)
                throw new InvalidOperationException("Only one stream delivery can be published at a time.");
            if (Interlocked.CompareExchange(
                    ref _localAbortDeliveryState,
                    LocalAbortDelivery,
                    0) == 0)
            {
                return true;
            }
        }
    }

    private void ReleaseLocalAbortDelivery()
    {
        if (Interlocked.CompareExchange(ref _localAbortDeliveryState, 0, LocalAbortDelivery) == LocalAbortDelivery)
            return;
        FinishObservedDelivery();
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync() => DisposeObservedLeaseAsync(Volatile.Read(ref _leaseState));

    private ValueTask DisposeObservedLeaseAsync(long activeLeaseState)
    {
        var leaseStatus = GetLeaseStatus(activeLeaseState);
        if (leaseStatus == LeaseInactive)
            return ValueTask.CompletedTask;

        if (leaseStatus == LeaseDisposing)
            return AwaitConcurrentDisposeAsync(activeLeaseState);

        if (leaseStatus != LeaseActive)
            return ValueTask.CompletedTask;

        var disposingLeaseState = unchecked(activeLeaseState + 1);
        var observedLeaseState = Interlocked.CompareExchange(
            ref _leaseState,
            disposingLeaseState,
            activeLeaseState);
        if (observedLeaseState != activeLeaseState)
        {
            // A contender from an old lease must never retry against a newly rented generation.
            return GetLeaseStatus(observedLeaseState) == LeaseDisposing &&
                IsSameLeaseGeneration(observedLeaseState, activeLeaseState)
                ? AwaitConcurrentDisposeAsync(observedLeaseState)
                : ValueTask.CompletedTask;
        }

        var terminal = Volatile.Read(ref _consumerTerminal);
        if (terminal == 0 && Interlocked.CompareExchange(
                ref _consumerTerminal, ConsumerTerminalAbandoned, 0) == 0)
        {
            _error ??= new OperationCanceledException(
                "The response stream consumer stopped before remote completion.");
            Volatile.Write(ref _completed, true);
            return MarkDisposedAndFinishDisposeAsync(
                notifyConsumerAbandoned: true,
                terminalPublished: false,
                disposingLeaseState: disposingLeaseState);
        }

        terminal = Volatile.Read(ref _consumerTerminal);
        var localReceiveFailure = terminal == ConsumerTerminalLocalReceiveFailure;
        var terminalPublished = terminal is ConsumerTerminalRemoteComplete or
            ConsumerTerminalLocalReceiveFailure;
        if (terminalPublished && Volatile.Read(ref _terminalPublicationState) != 2)
            return AwaitTerminalPublicationAndFinishDisposeAsync(
                localReceiveFailure,
                disposingLeaseState);

        return MarkDisposedAndFinishDisposeAsync(
            notifyConsumerAbandoned: localReceiveFailure,
            terminalPublished: terminalPublished,
            disposingLeaseState: disposingLeaseState);
    }

    private ValueTask AwaitConcurrentDisposeAsync(long disposingLeaseState)
    {
        if (Volatile.Read(ref _disposeFinalizedLeaseState) == disposingLeaseState ||
            Volatile.Read(ref _leaseState) != disposingLeaseState)
        {
            return ValueTask.CompletedTask;
        }

        while (true)
        {
            if (Volatile.Read(ref _disposeFinalizedLeaseState) == disposingLeaseState ||
                Volatile.Read(ref _leaseState) != disposingLeaseState)
            {
                return ValueTask.CompletedTask;
            }

            var existing = Volatile.Read(ref _disposeCompletion);
            if (existing is not null)
            {
                if (existing.LeaseState != disposingLeaseState)
                {
                    // We may be the delayed caller. Never clear a newer rental's waiter.
                    if (Volatile.Read(ref _leaseState) != disposingLeaseState)
                        return ValueTask.CompletedTask;
                    // A delayed old-generation contender can lose the return race and install
                    // after this instance has already been rented again. Remove only the stale
                    // holder it observed, then let the current generation establish its own.
                    Interlocked.CompareExchange(ref _disposeCompletion, null, existing);
                    continue;
                }

                if (Volatile.Read(ref _disposeFinalizedLeaseState) == disposingLeaseState ||
                    Volatile.Read(ref _leaseState) != disposingLeaseState)
                {
                    existing.Completion.TrySetResult();
                }

                return new ValueTask(existing.Completion.Task);
            }

            var created = new DisposeCompletion(disposingLeaseState);
            InvokeTestHook(0);
            if (Interlocked.CompareExchange(ref _disposeCompletion, created, null) is not null)
                continue;

            if (Volatile.Read(ref _disposeFinalizedLeaseState) == disposingLeaseState ||
                Volatile.Read(ref _leaseState) != disposingLeaseState)
            {
                created.Completion.TrySetResult();
                Interlocked.CompareExchange(ref _disposeCompletion, null, created);
            }

            return new ValueTask(created.Completion.Task);
        }
    }

    private ValueTask MarkDisposedAndFinishDisposeAsync(
        bool notifyConsumerAbandoned,
        bool terminalPublished,
        long disposingLeaseState)
    {
        // Close the single-consumer boundary before waking a suspended move.
        // Any delivery that already owns it may finish before the buffer drain.
        Interlocked.Or(ref _localAbortDeliveryState, DeliveryClosed);
        Volatile.Write(ref _disposed, true);

        var dispatchState = Volatile.Read(ref _dispatchState);
        if (dispatchState is null)
        {
            Signal();
        }
        else
        {
            lock (_dispatchStateGate)
            {
                if (Volatile.Read(ref _dispatchState) is { } boundDispatchState)
                {
                    if (terminalPublished)
                    {
                        // A terminal close is already published. Consumer disposal
                        // performs the second close only after that close ended.
                        boundDispatchState.Close();
                    }
                    else
                    {
                        CloseFirstTerminalDispatchState(boundDispatchState);
                    }
                }
                Signal();
            }
        }

        // Stop StreamManager from accepting another frame before observing that the
        // already-acquired dispatches drained. This makes the final WindowUpdate and
        // Cancel ordering deterministic without adding synchronization to normal reads.
        if (dispatchState?.HasActiveDispatches == true)
        {
            return AwaitDispatchesAndFinishDisposeAsync(
                notifyConsumerAbandoned,
                dispatchState,
                disposingLeaseState);
        }

        return FinishDisposeAsync(notifyConsumerAbandoned, dispatchState, disposingLeaseState);
    }

    // Must be called while _dispatchStateGate is held. It lets a late Bind race the first
    // terminal publication without turning a state-free terminal path into a locked path.
    private void CloseFirstTerminalDispatchState(IStreamDispatchState dispatchState)
    {
        if (Interlocked.CompareExchange(ref _terminalDispatchStateClosed, 1, 0) == 0)
            dispatchState.Close();
    }

    private async ValueTask AwaitDispatchesAndFinishDisposeAsync(
        bool notifyConsumerAbandoned,
        IStreamDispatchState dispatchState,
        long disposingLeaseState)
    {
        await dispatchState.WaitForDispatchesDrainedAsync().ConfigureAwait(false);
        await FinishDisposeAsync(
            notifyConsumerAbandoned,
            dispatchState,
            disposingLeaseState).ConfigureAwait(false);
    }

    private ValueTask FinishDisposeAsync(
        bool notifyConsumerAbandoned,
        IStreamDispatchState? dispatchState,
        long disposingLeaseState)
    {
        if ((Volatile.Read(ref _localAbortDeliveryState) & LocalAbortDelivery) != 0 &&
            ObserveDelivery() is { } delivery)
            return AwaitDeliveryAndFinishDisposeAsync(delivery, notifyConsumerAbandoned, dispatchState, disposingLeaseState);

        // A generated reader may have pinned a multiword Current snapshot
        // before disposal left Active. Defer clearing to exclusive pool return
        // in that case, so disposal cannot tear a struct under the reader.
        if (Volatile.Read(ref _consumerOperations) == 0)
            SetCurrent(default);
        try
        {
            if (Volatile.Read(ref _consumerTerminal) is ConsumerTerminalLocalAbort or ConsumerTerminalLocalReceiveFailure)
            {
                // A strong local stop can race disposal after overflow. Whichever side
                // drains the items must own their credit callback through its return.
                DrainLocalAbortBufferOnDispose();
            }
            else
            {
                // A dispatch acquired before Close may have published an item or returned
                // receive credit after DisposeAsync began. Drain only after it is quiescent.
                var discardedBytes = 0;
                while (TryDequeueCore(out _, out var encodedByteCount))
                    discardedBytes = checked(discardedBytes + encodedByteCount);
                if (discardedBytes != 0)
                    NotifyBytesConsumed(discardedBytes);
            }
            if (notifyConsumerAbandoned)
            {
                if (_consumerAbandonedAsync is { } callback)
                {
                    var completion = callback(_consumerAbandonedRequestId, dispatchState);
                    if (!completion.IsCompletedSuccessfully)
                        return AwaitConsumerAbandonmentAndFinalizeAsync(
                            completion,
                            disposingLeaseState);
                    completion.GetAwaiter().GetResult();
                }
                else
                {
                    _consumerAbandoned?.Invoke(_consumerAbandonedRequestId);
                }
            }
        }
        catch
        {
            FinalizeDispose(disposingLeaseState);
            throw;
        }

        FinalizeDispose(disposingLeaseState);
        return ValueTask.CompletedTask;
    }

    private async ValueTask AwaitConsumerAbandonmentAndFinalizeAsync(
        ValueTask completion,
        long disposingLeaseState)
    {
        try
        {
            await completion.ConfigureAwait(false);
        }
        finally
        {
            FinalizeDispose(disposingLeaseState);
        }
    }

    private void FinalizeDispose(long disposingLeaseState)
    {
        if (Volatile.Read(ref _disposeFinalizedLeaseState) == disposingLeaseState ||
            Volatile.Read(ref _leaseState) != disposingLeaseState)
        {
            return;
        }

        // Publish finalization before looking for the lazy concurrent-dispose waiter. A waiter
        // installed immediately afterwards observes this state and completes itself, so the
        // common first-dispose path needs neither a lock nor a completion allocation.
        Signal();
        var afterFinalized = Volatile.Read(ref _testHooks)?[9];
        Volatile.Write(ref _disposeFinalizedLeaseState, disposingLeaseState);
        afterFinalized?.Invoke();
        // Fenced re-read (issue #206): same store->load hazard as the remote-terminal
        // publication pair — a plain Volatile.Read could observe a null completion before the
        // finalization store above is globally visible and miss a waiter that installed itself
        // between the two accesses.
        var completion = Interlocked.CompareExchange(ref _disposeCompletion, null, null);
        if (completion?.LeaseState == disposingLeaseState)
            completion.Completion.TrySetResult();

        TryReturnToPool(disposingLeaseState);
    }

    private sealed class DisposeCompletion(long leaseState)
    {
        internal long LeaseState { get; } = leaseState;

        internal TaskCompletionSource Completion { get; } = new(
            TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
