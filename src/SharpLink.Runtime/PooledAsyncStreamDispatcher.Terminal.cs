namespace SharpLink.Runtime;

// Keeps receive-terminal publication, including the consumer-disposal handshake,
// isolated from the dispatcher's hot data and pooling paths.
internal sealed partial class PooledAsyncStreamDispatcher<T>
{
    // Kept for clients compiled against the 3.0.0 Runtime friend assembly.
    internal Func<ValueTask> CapturePhysicalLeaseClose()
    {
        var captured = CapturePhysicalLeaseGeneration();
        return () => DisposeCapturedLeaseAsync(captured);
    }

    internal StreamPhysicalLease CapturePhysicalLease()
        => new(this, CapturePhysicalLeaseGeneration());

    ValueTask IStreamPhysicalLeaseOwner.DisposeCapturedLeaseAsync(long generation)
        => DisposeCapturedLeaseAsync(generation);

    internal long CapturePhysicalLeaseGeneration() => Volatile.Read(ref _leaseState);

    internal ValueTask DisposeCapturedLeaseAsync(long captured)
    {
        var observed = Volatile.Read(ref _leaseState);
        return IsSameLeaseGeneration(captured, observed)
            ? DisposeObservedLeaseAsync(observed)
            : ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public void Complete(bool isError, string? errorMessage)
    {
        var message = string.IsNullOrWhiteSpace(errorMessage) ? "Remote Error" : errorMessage;
        Complete(isError
            ? new SharpLinkException(SharpLinkErrorCode.RemoteError, message)
            : null);
    }

    /// <inheritdoc />
    public void Complete(Exception? exception)
        => CompleteCore(exception, ConsumerTerminalRemoteComplete);

    // Receive-buffer exhaustion is a local terminal, not a peer StreamComplete. Keep the
    // admitted-buffer draining semantics, but retain abandonment ownership for DisposeAsync.
    private void CompleteLocalReceiveFailure(Exception exception)
        => CompleteCore(exception, ConsumerTerminalLocalReceiveFailure);

    private void CompleteCore(Exception? exception, int terminal)
    {
        if (Interlocked.CompareExchange(ref _consumerTerminal, terminal, 0) != 0)
            return;

        // The no-state path is the regular server-stream lifecycle. Keep it free of locks and
        // allocations; a consumer that catches the narrow terminal-publication race joins through
        // the lazy completion below instead of observing a partially published terminal state.
        Volatile.Write(ref _terminalPublicationState, 1);
        _error = exception;
        Volatile.Write(ref _completed, true);
        try
        {
            var dispatchState = Volatile.Read(ref _dispatchState);
            if (dispatchState is null)
            {
                Signal();
                return;
            }

            lock (_dispatchStateGate)
            {
                if (Volatile.Read(ref _dispatchState) is { } boundDispatchState)
                    CloseFirstTerminalDispatchState(boundDispatchState);
                Signal();
            }
        }
        finally
        {
            InvokeTestHook(1);

            // Publish only after the first terminal Close and Signal are complete. A racing
            // consumer DisposeAsync then performs its own second Close in sequence.
            Volatile.Write(ref _terminalPublicationState, 2);

            // Fenced re-read (issue #206): a Volatile.Read here can be performed before the
            // release store above becomes globally visible (x86 store-buffer reordering against
            // a cache line the consumer is concurrently reading), so a waiter that installs its
            // completion between the two accesses would miss the signal while its own state
            // re-check still observes 1 — the dispose then hangs forever and strands its
            // NotInParallel constraint key in the test engine. Interlocked.CompareExchange
            // with equal operands is a full-fence read that returns the latest value and
            // writes nothing, so it cannot observe the field before the state store commits.
            var waiters = Interlocked.CompareExchange(ref _terminalWaiters, null, null);
            if (waiters is not null)
                Interlocked.CompareExchange(ref waiters.Publication, null, null)?.TrySetResult();
        }
    }

    private async ValueTask AwaitTerminalPublicationAndFinishDisposeAsync(
        bool notifyConsumerAbandoned,
        long disposingLeaseState)
    {
        await WaitForTerminalPublicationAsync().ConfigureAwait(false);
        await MarkDisposedAndFinishDisposeAsync(
            notifyConsumerAbandoned,
            terminalPublished: true,
            disposingLeaseState: disposingLeaseState).ConfigureAwait(false);
    }

    private ValueTask WaitForTerminalPublicationAsync()
    {
        if (Volatile.Read(ref _terminalPublicationState) == 2)
            return ValueTask.CompletedTask;

        InvokeTestHook(2);

        var waiters = GetTerminalWaiters();
        var completion = Volatile.Read(ref waiters.Publication);
        if (completion is null)
        {
            var created = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            completion = Interlocked.CompareExchange(ref waiters.Publication, created, null) ?? created;
        }

        InvokeTestHook(3);

        // Fenced re-read (issue #206): mirrors the publisher-side fence in Complete. The
        // install CAS above is already a full barrier, but a fenced read keeps the two sides
        // symmetric so neither half of the double-check can observe a stale publication state.
        if (Interlocked.CompareExchange(ref _terminalPublicationState, 0, 0) == 2)
            completion.TrySetResult();

        return new ValueTask(completion.Task);
    }

    // The caller still holds the registration lease. Local abort snapshots
    // receive credit before claiming the terminal, then looks up the route.
    // If that lookup raced publication, close the bound entry before testing
    // for dispatches. A busy entry was visible to the abort and its drain owns it.
    internal bool TryCloseAbortedRegistration()
    {
        if (Volatile.Read(ref _consumerTerminal) != ConsumerTerminalLocalAbort)
            return false;

        lock (_dispatchStateGate)
        {
            if (Volatile.Read(ref _dispatchState) is not { } state || state.IsDetached)
                return false;
            CloseFirstTerminalDispatchState(state);
            return !state.HasActiveDispatches;
        }
    }

    long IStreamLocalAbortDispatcher.CapturePhysicalLeaseGeneration() => CapturePhysicalLeaseGeneration();

    void IStreamLocalAbortDispatcher.AllowLateAbandonment(long generation)
    {
        // Only the original route may gain permission. Read it before checking
        // the rental so a delayed old owner cannot authorize a new request.
        var state = Volatile.Read(ref _dispatchState);
        if (IsSameLeaseGeneration(generation, Volatile.Read(ref _leaseState)))
            state?.AllowLateAbandonment();
    }

    void IStreamLocalAbortDispatcher.CompleteLocalAbort(Exception? exception)
        => TryCompleteLocalAbort(CapturePhysicalLeaseGeneration(), exception);

    StreamLocalAbortResult IStreamLocalAbortDispatcher.TryCompleteLocalAbort(long generation, Exception? exception)
        => TryCompleteLocalAbort(generation, exception);

    private StreamLocalAbortResult TryCompleteLocalAbort(long generation, Exception? exception)
    {
        var observed = Volatile.Read(ref _leaseState);
        if (!IsSameLeaseGeneration(generation, observed))
            return StreamLocalAbortResult.ConsumerOwnsCancellation;
        if (!TryAcquireObservedDispatch(observed))
            return ReserveExistingTerminalCancellation(generation);

        if (Volatile.Read(ref _consumerTerminal) != 0 || !TryClaimLocalAbort(exception))
        {
            try { return ReserveExistingTerminalCancellation(generation); }
            finally { ReleaseDispatch(observed); }
        }

        Volatile.Write(ref _localAbortRetentionLeaseState, observed);
        try
        {
            // Pair with BindDispatchState's CAS. Either this abort sees the binding
            // or the late binder sees _completed and closes before publishing.
            if (Interlocked.CompareExchange(ref _dispatchState, null, null) is null)
            {
                Signal();
            }
            else
            {
                lock (_dispatchStateGate)
                {
                    if (Volatile.Read(ref _dispatchState) is { } boundDispatchState)
                        CloseFirstTerminalDispatchState(boundDispatchState);
                    Signal();
                }
            }
            return StreamLocalAbortResult.Claimed;
        }
        catch
        {
            Interlocked.Exchange(ref _localAbortRetentionLeaseState, 0);
            ReleaseDispatch(observed);
            throw;
        }
    }

    private StreamLocalAbortResult ReserveExistingTerminalCancellation(long generation)
    {
        // A receive failure retains its original error. Its Dispose can still
        // report abandonment after the pending slot was taken.
        // Read the non-reusable route before rechecking the rental generation.
        var state = Volatile.Read(ref _dispatchState);
        if (!IsSameLeaseGeneration(generation, Volatile.Read(ref _leaseState)) ||
            state?.TryClaimCancellation() == false)
            return StreamLocalAbortResult.ConsumerOwnsCancellation;
        return StreamLocalAbortResult.ExistingTerminal;
    }

    private const int DeliveryClosed = 0b0100;
    private const int DeliveryObserved = 0b1000;
    private const int LocalAbortDrainsBuffer = 1;
    private const int DisposalDrainsBuffer = 2;

    // Allocate only for a terminal join or a discard that can be joined.
    // Ordinary dispatchers retain a single reference for all three cases.
    private sealed class TerminalWaiters
    {
        internal TaskCompletionSource? Publication;
        internal TaskCompletionSource? Delivery;
        internal Task<Exception?>? DisposalCredit;
    }

    private TerminalWaiters GetTerminalWaiters()
    {
        if (Volatile.Read(ref _terminalWaiters) is { } current)
            return current;
        var created = new TerminalWaiters();
        return Interlocked.CompareExchange(ref _terminalWaiters, created, null) ?? created;
    }

    // Only a reader already publishing Current or its receive credit needs a join.
    // A suspended move with no delivery must remain free to resume after disposal.
    private Task? ObserveDelivery()
    {
        lock (_dispatchStateGate)
        {
            while (true)
            {
                var state = Volatile.Read(ref _localAbortDeliveryState);
                if ((state & LocalAbortDelivery) == 0)
                    return null;
                var waiters = GetTerminalWaiters();
                if (waiters.Delivery is not null)
                    return waiters.Delivery.Task;
                if (Interlocked.CompareExchange(ref _localAbortDeliveryState,
                        state | DeliveryObserved, state) == state)
                {
                    waiters.Delivery = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    return waiters.Delivery.Task;
                }
            }
        }
    }

    private void FinishObservedDelivery()
    {
        // Dispose can close a delivery just before installing its waiter. Clear
        // both bits under the same gate so it will either join or see the release.
        TaskCompletionSource? completion;
        lock (_dispatchStateGate)
        {
            var waiters = Volatile.Read(ref _terminalWaiters);
            completion = waiters?.Delivery;
            if (waiters is not null)
                waiters.Delivery = null;
            Interlocked.And(ref _localAbortDeliveryState, ~(LocalAbortDelivery | DeliveryObserved));
        }
        completion?.SetResult();
    }

    private async ValueTask AwaitDeliveryAndFinishDisposeAsync(Task delivery, bool notifyConsumerAbandoned,
        IStreamDispatchState? dispatchState, long disposingLeaseState)
    {
        await delivery.ConfigureAwait(false);
        await FinishDisposeAsync(notifyConsumerAbandoned, dispatchState, disposingLeaseState).ConfigureAwait(false);
    }

    ValueTask IStreamLocalAbortDispatcher.JoinDisposalAsync(long generation)
    {
        var observed = Volatile.Read(ref _leaseState);
        if (!IsSameLeaseGeneration(generation, observed))
            return ValueTask.CompletedTask;
        // Only a subsequent strong local stop reaches this point. After overflow
        // alone the consumer may still read every item accepted before the error.
        if (Volatile.Read(ref _consumerTerminal) == ConsumerTerminalLocalReceiveFailure &&
            TryAcquireObservedDispatch(observed))
            return RetireFailedReceiveAsync(observed);
        if ((Volatile.Read(ref _localAbortDeliveryState) & LocalAbortDelivery) != 0 &&
            TryAcquireObservedDispatch(observed))
        {
            try
            {
                if (ObserveDelivery() is { } delivery)
                    return AwaitDeliveryAndJoinDisposalAsync(delivery, generation);
            }
            finally { ReleaseDispatch(observed); }
        }
        return JoinCurrentDisposalAsync(generation);
    }

    private async ValueTask RetireFailedReceiveAsync(long generation)
    {
        // On Cancel the peer releases all remaining send credit immediately. A
        // second stream can then use the full connection window. Retire unread
        // items before that Cancel, preserving both Current and the first error.
        try
        {
            if ((Interlocked.Or(ref _localAbortDeliveryState, DeliveryClosed) & LocalAbortDelivery) != 0 &&
                ObserveDelivery() is { } delivery)
                await delivery.ConfigureAwait(false);
            if (BeginLocalAbortRetirement() is { } pending &&
                await pending.ConfigureAwait(false) is { } failure)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
        }
        finally { ReleaseDispatch(generation); }
        await JoinCurrentDisposalAsync(generation).ConfigureAwait(false);
    }

    private async ValueTask AwaitDeliveryAndJoinDisposalAsync(Task delivery, long generation)
    {
        await delivery.ConfigureAwait(false);
        await JoinCurrentDisposalAsync(generation).ConfigureAwait(false);
    }

    private ValueTask JoinCurrentDisposalAsync(long generation)
    {
        var observed = Volatile.Read(ref _leaseState);
        return IsSameLeaseGeneration(generation, observed) && GetLeaseStatus(observed) == LeaseDisposing
            ? AwaitConcurrentDisposeAsync(observed)
            : ValueTask.CompletedTask;
    }

    void IStreamLocalAbortDispatcher.RetireLocalAbortBuffer()
    {
        var generation = Volatile.Read(ref _localAbortRetentionLeaseState);
        if (generation == 0)
            return;
        // Legacy clients use synchronous retirement. A concurrent disposal owns
        // its own lifetime through the last credit callback.
        if (Interlocked.CompareExchange(ref _localAbortRetentionLeaseState, 0, generation) != generation)
            return;
        try { _ = BeginLocalAbortRetirement(); }
        finally { ReleaseDispatch(generation); }
    }

    private Task<Exception?>? BeginLocalAbortRetirement()
    {
        var owner = Interlocked.CompareExchange(ref _localAbortBufferRetired, LocalAbortDrainsBuffer, 0);
        if (owner == 0)
            DrainLocalAbortBuffer();
        // The dispatch lease prevents reuse until this owner has joined disposal.
        return owner == DisposalDrainsBuffer ? Volatile.Read(ref _terminalWaiters)!.DisposalCredit : null;
    }

    async ValueTask IStreamLocalAbortDispatcher.RetireLocalAbortBufferAsync(long generation)
    {
        if (generation == 0 ||
            Interlocked.CompareExchange(ref _localAbortRetentionLeaseState, 0, generation) != generation)
            return;
        try
        {
            if (BeginLocalAbortRetirement() is { } pending &&
                await pending.ConfigureAwait(false) is { } failure)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
        }
        finally { ReleaseDispatch(generation); }
    }
}
