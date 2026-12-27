namespace SharpLink.Runtime;

internal sealed partial class PreAdmissionStreamDispatcher
{
    private Task? _physicalChildDisposal;
    private bool _joinPhysicalChildDisposal;

    internal void RequirePhysicalChildJoin()
    {
        lock (_gate)
            _joinPhysicalChildDisposal = true;
    }

    // Phase one changes admission only. Do not request detach, take buffered items,
    // signal completions or invoke any child/credit callback until every sibling closes.
    internal void CloseChildAdmission()
    {
        lock (_gate)
        {
            _localAbandonRequested = true;
            _discarding = true;
            _childClosed = true;
        }
    }

    // The route is about to release its parent lease. Keep the child claimed
    // until abandonment starts disposal, even if the parent detaches meanwhile.
    internal bool TryBeginRouteAbandon()
    {
        lock (_gate)
        {
            if (_localAbandonRequested)
                return false;
            _localAbandonRequested = true;
            _discarding = true;
            _childClosed = true;
            _activeChildDispatches++;
            return true;
        }
    }

    internal void FinishRouteAbandon()
    {
        try { CompleteClosedChildAbandon(); }
        finally { ReleaseChildDispatch(); }
    }

    internal void CompleteClosedChildAbandon()
        => Abandon(out _, admissionAlreadyClosed: true);

    internal async ValueTask WaitForAbandonedChildAsync()
    {
        Task? detached;
        lock (_gate)
        {
            detached = (_childDetached && !_childDetachFinalizing) || (!_attachmentInProgress &&
                _dispatcher is null && !_childDetachFinalizing)
                ? null
                : (_childDetachedCompletion ??= new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }
        if (detached is not null)
            await detached.ConfigureAwait(false);
        Task? disposal;
        lock (_gate)
            disposal = _physicalChildDisposal;
        if (disposal is not null)
        {
            await disposal.ConfigureAwait(false);
            lock (_gate)
                if (ReferenceEquals(_physicalChildDisposal, disposal))
                    _physicalChildDisposal = null;
        }
    }

    private void DiscardAndFinalize(BufferedItem[] items, TaskCompletionSource? drained = null)
    {
        try { DiscardBufferedItems(items); }
        finally
        {
            drained?.TrySetResult();
            TryFinalizeChildDetach();
        }
    }

    private void DiscardBufferedItems(BufferedItem[] items)
    {
        Exception? failure = null;
        foreach (var item in items)
        {
            try { ReleaseBufferedItem(item, notifyBytesConsumed: true); }
            catch (Exception error)
            {
                failure = failure is null ? error : new AggregateException(failure, error);
            }
        }
        if (failure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
    }

    private void RollbackUnboundAttachment()
    {
        // Another route owns this dispatcher. Never complete, detach, dispose or
        // replace credit on its behalf. A live mailbox can accept a different child.
        TaskCompletionSource? detached;
        BufferedItem[] discarded = [];
        lock (_gate)
        {
            _dispatcher = null;
            _childLease = null;
            _attachmentInProgress = false;
            _disposeChildOnDetach = false;
            if (_childDetachRequested)
            {
                _discarding = true;
                discarded = TakeBufferedItemsLocked();
            }
            detached = _childDetachedCompletion;
            _childDetachedCompletion = null;
        }
        try { DiscardBufferedItems(discarded); }
        finally { detached?.TrySetResult(); }
    }

    private void ReleaseChildDispatch()
    {
        TaskCompletionSource? dispatchesDrained = null;
        lock (_gate)
        {
            if (--_activeChildDispatches < 0)
            {
                _activeChildDispatches++;
                throw new InvalidOperationException("Inbound stream mailbox child dispatch count underflowed.");
            }
            if (_activeChildDispatches == 0)
                dispatchesDrained = TakeDispatchesDrainedCompletionLocked();
        }

        dispatchesDrained?.TrySetResult();
        TryFinalizeChildDetach();
    }

    private void TryFinalizeChildDetach()
    {
        ChildDetachWork work;
        lock (_gate)
        {
            if (!_childDetachRequested || _childDetached || _childDetachFinalizing ||
                _attachmentInProgress || _activeChildDispatches != 0 || _dispatcher is null)
            {
                return;
            }

            _childDetachFinalizing = true;
            work = new ChildDetachWork(
                _dispatcher,
                _childLease,
                _disposeChildOnDetach);
            _dispatcher = null;
        }

        // Local abandonment starts disposal before IsDetached becomes visible. A pooled child
        // therefore cannot return/re-rent until this mailbox has performed its final operation.
        var disposal = work.DisposeChild
            ? BeginAbandonedDispatcherDisposal(work.Dispatcher) : null;

        TaskCompletionSource? detachedCompletion;
        lock (_gate)
        {
            // Existing unjoined callers retain their prior observation-only lifetime.
            // Only a captured invocation owns this task beyond child detachment.
            _physicalChildDisposal = _joinPhysicalChildDisposal ? disposal : null;
            _childDetached = true;
            _childLease = null;
            _disposeChildOnDetach = false;
        }

        try { work.Lease?.OnDispatchesDrained(); }
        finally
        {
            lock (_gate)
            {
                _childDetachFinalizing = false;
                detachedCompletion = _childDetachedCompletion;
                _childDetachedCompletion = null;
            }
            detachedCompletion?.TrySetResult();
        }
    }

    private static Task? BeginAbandonedDispatcherDisposal(IStreamDispatcher dispatcher)
    {
        if (dispatcher is not IAsyncDisposable asyncDisposable)
        {
            try
            {
                dispatcher.Complete(new OperationCanceledException(
                    "The inbound stream consumer completed before peer terminal."));
            }
            catch { }
            return null;
        }

        try
        {
            var disposal = asyncDisposable.DisposeAsync();
            if (disposal.IsCompletedSuccessfully)
            {
                disposal.GetAwaiter().GetResult();
                return null;
            }
            return ObserveAbandonedDispatcherDisposalAsync(disposal);
        }
        catch { return null; }
    }

    private static async Task ObserveAbandonedDispatcherDisposalAsync(ValueTask disposal)
    {
        try { await disposal.ConfigureAwait(false); }
        catch { }
    }
}
