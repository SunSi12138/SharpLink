namespace SharpLink.Runtime;

internal sealed partial class PreAdmissionStreamDispatcher
{
    private Task? _physicalDisposal;
    private bool _joinPhysicalDisposal;

    internal void RequirePhysicalChildJoin()
    {
        lock (_gate)
            _joinPhysicalDisposal = true;
    }

    // Phase one changes admission only. Do not request detach, take buffered items,
    // signal completions or invoke any child/credit callback until every sibling closes.
    internal void CloseChildAdmission(bool abandon = true)
    {
        lock (_gate)
        {
            // Tracked generated readers own their own generation-specific
            // disposal. Only a captured OneWay drain abandons the child here.
            _localAbandonRequested |= abandon;
            BeginDrainLocked();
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
            BeginDrainLocked();
            _activeConsumerOperations++;
            return true;
        }
    }

    internal void FinishRouteAbandon()
    {
        try { CompleteClosedChildAbandon(); }
        finally { ReleaseConsumerOperation(); }
    }

    internal void CompleteClosedChildAbandon()
        => Abandon(out _, admissionAlreadyClosed: true);

    internal async ValueTask WaitForAbandonedChildAsync()
    {
        Task? detached;
        lock (_gate)
        {
            detached = _phase == InboundStreamPhase.Closed && !_retiring
                ? null
                : (_closedCompletion ??= new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }
        if (detached is not null)
            await detached.ConfigureAwait(false);
        Task? disposal;
        lock (_gate)
            disposal = _physicalDisposal;
        if (disposal is not null)
        {
            await disposal.ConfigureAwait(false);
            lock (_gate)
                if (ReferenceEquals(_physicalDisposal, disposal))
                    _physicalDisposal = null;
        }
    }

    private void DiscardAndFinalize(Queue<BufferedItem>? items, TaskCompletionSource? drained = null)
    {
        try { DiscardBufferedItems(items); }
        finally
        {
            drained?.TrySetResult();
            TryRetireConsumer();
        }
    }

    private void DiscardBufferedItems(Queue<BufferedItem>? items)
    {
        Exception? failure = null;
        while (items is not null && items.TryDequeue(out var item))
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
        // Another route owns the proposed buffer. Leave its generation and
        // callback untouched, and let a live stream accept another receiver.
        Queue<BufferedItem>? discarded = null;
        lock (_gate)
        {
            _consumer = null;
            _bufferGeneration = 0;
            _activating = false;
            if (_retireRequested)
                discarded = TakeBufferedItemsLocked();
        }
        DiscardAndFinalize(discarded);
    }

    private void ReleaseConsumerOperation()
    {
        TaskCompletionSource? drained = null;
        IStreamDispatcher? terminal = null;
        Exception? error = null;
        lock (_gate)
        {
            if (_activeConsumerOperations == 0)
                throw new InvalidOperationException("Inbound stream consumer operation count underflowed.");
            if (--_activeConsumerOperations != 0)
                return;

            // Every requester of retirement also attempts it after releasing
            // this gate. A later request therefore cannot miss the last release.
            if (!_completed && !_retireRequested && _operationsDrained is null)
                return;

            // A terminal racing a live decode must follow the admitted item.
            // Keep the same pin through publication so disposal cannot win the gap.
            if (_completed && !_activating && TryAcquireCompletionDispatchLocked(out terminal))
                error = _completion;
            else
                drained = TakeDispatchesDrainedCompletionLocked();
        }

        if (terminal is not null)
            CompleteAttachedDispatcher(terminal, error);
        else
        {
            drained?.TrySetResult();
            TryRetireConsumer();
        }
    }

    private void TryRetireConsumer()
    {
        IStreamDispatcher? receiver;
        bool dispose;
        lock (_gate)
        {
            if (!_retireRequested || _phase == InboundStreamPhase.Closed ||
                _retiring || _activating || _activeConsumerOperations != 0)
                return;

            // A captured invocation must still be able to join disposal if
            // session shutdown removed an idle route before invocation exit.
            if (_joinPhysicalDisposal && !_localAbandonRequested && _consumer is not null)
                return;
            BeginDrainLocked();
            _retiring = true;
            receiver = _consumer;
            _consumer = null;
            dispose = _localAbandonRequested;
        }

        // Start disposal before publishing Closed. A borrowed buffer cannot
        // re-enter the pool while any callback still owns the consumer view.
        var disposal = dispose && receiver is not null
            ? BeginAbandonedDispatcherDisposal(receiver) : null;
        lock (_gate)
        {
            _physicalDisposal = _joinPhysicalDisposal ? disposal : null;
            _phase = InboundStreamPhase.Closed;
        }

        try
        {
            if (receiver is IInboundStreamBuffer buffer)
                buffer.Retire(_bufferGeneration);
            else if (receiver is IStreamDispatchLease lease)
                lease.OnDispatchesDrained();
        }
        finally
        {
            TaskCompletionSource? detached;
            lock (_gate)
            {
                _retiring = false;
                detached = _closedCompletion;
                _closedCompletion = null;
            }
            detached?.TrySetResult();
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
