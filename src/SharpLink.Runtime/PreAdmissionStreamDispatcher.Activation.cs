namespace SharpLink.Runtime;

internal sealed partial class PreAdmissionStreamDispatcher
{
    private async Task ReplayBufferedItemsAsync(IStreamDispatcher dispatcher)
    {
        try
        {
            while (true)
            {
                BufferedItem item;
                Func<ReadOnlySequence<byte>, PreAdmissionDecodedPayload>? decoder;
                IStreamDispatcher? completionDispatcher = null;
                Exception? completion = null;
                bool stop;
                lock (_gate)
                {
                    if (IsDrainingLocked || !ReferenceEquals(_consumer, dispatcher))
                    {
                        _activating = false;
                        _replayedDuringAttach = 0;
                        item = default;
                        decoder = null;
                        stop = true;
                    }
                    else if (_items is not null && _items.TryDequeue(out item))
                    {
                        _replayedDuringAttach++;
                        _activeConsumerOperations++;
                        decoder = _decodeCompressed;
                        stop = false;
                    }
                    else
                    {
                        // The last replay has finished. New ingress enters the
                        // typed consumer directly, even if the route lives on.
                        _items = null;
                        _activating = false;
                        _replayedDuringAttach = 0;
                        item = default;
                        decoder = null;
                        stop = true;
                        if (_completed && TryAcquireCompletionDispatchLocked(out completionDispatcher))
                            completion = _completion;
                    }
                }

                if (completionDispatcher is not null)
                    CompleteAttachedDispatcher(completionDispatcher, completion);
                if (stop)
                    return;

                try
                {
                    var bufferedPayload = new ReadOnlySequence<byte>(item.Owner.WrittenMemory);
                    var dispatch = Deliver(dispatcher, bufferedPayload, item.EncodedByteCount,
                        item.IsCompressed, decoder);
                    await dispatch.ConfigureAwait(false);
                }
                finally
                {
                    ReleaseBufferedItem(item, notifyBytesConsumed: false);
                }
            }
        }
        catch (Exception exception)
        {
            FailAttachment(dispatcher, exception);
            throw;
        }
        finally
        {
            FinalizeAttachmentEnd();
        }
    }

    private static async Task ObserveReplayFailureAsync(Task replay)
    {
        try { await replay.ConfigureAwait(false); }
        catch { }
    }

    private void FailAttachment(IStreamDispatcher dispatcher, Exception exception)
    {
        Queue<BufferedItem>? discarded;
        IStreamDispatcher? completionDispatcher = null;
        lock (_gate)
        {
            if (!ReferenceEquals(_consumer, dispatcher))
                return;

            _activating = false;
            _replayedDuringAttach = 0;
            if (!_completed)
            {
                _completed = true;
                _completion = exception;
            }
            if (!IsDrainingLocked)
            {
                BeginDrainLocked();
                _activeConsumerOperations++;
                completionDispatcher = dispatcher;
            }
            _retireRequested = true;
            discarded = TakeBufferedItemsLocked();
        }

        try { DiscardBufferedItems(discarded); }
        catch (Exception cleanupFailure) { throw new AggregateException(exception, cleanupFailure); }
        finally
        {
            if (completionDispatcher is not null)
            {
                try { CompleteAttachedDispatcher(completionDispatcher, exception); }
                catch { }
            }
            TryRetireConsumer();
        }
    }

    private void FinalizeAttachmentEnd()
    {
        Queue<BufferedItem>? discarded = null;
        lock (_gate)
        {
            if (_activating)
                return;
            if (_retireRequested)
            {
                discarded = TakeBufferedItemsLocked();
            }
        }

        DiscardAndFinalize(discarded);
    }

    private void ConfigureAttachedDispatcher(IStreamDispatcher dispatcher)
    {
        while (true)
        {
            Action<long, ushort, int>? bytesConsumed;
            long requestId;
            ushort streamId;
            int version;
            lock (_gate)
            {
                if (_localAbandonRequested || !ReferenceEquals(_consumer, dispatcher) ||
                    !_activating)
                {
                    return;
                }
                bytesConsumed = _bytesConsumed;
                requestId = _requestId;
                streamId = _streamId;
                version = _configurationVersion;
            }

            if (dispatcher is IStreamConsumptionAwareDispatcher consumptionAware)
                consumptionAware.SetBytesConsumedCallback(bytesConsumed, requestId, streamId);

            lock (_gate)
            {
                if (_localAbandonRequested || !ReferenceEquals(_consumer, dispatcher) ||
                    !_activating || version == _configurationVersion)
                {
                    return;
                }
            }
        }
    }

    private bool TryAcquireCompletionDispatchLocked(out IStreamDispatcher? dispatcher)
    {
        dispatcher = null;
        if (_phase != InboundStreamPhase.Active || _activeConsumerOperations != 0 ||
            _consumer is null || _retiring)
        {
            return false;
        }

        BeginDrainLocked();
        _activeConsumerOperations++;
        dispatcher = _consumer;
        return true;
    }

    private ValueTask DispatchAttachedAcquired(
        IStreamDispatcher dispatcher,
        ReadOnlySequence<byte> payload,
        int encodedByteCount)
    {
        var pending = false;
        try
        {
            var dispatch = dispatcher switch
            {
                IInboundStreamBuffer buffer => buffer.AppendAsync(payload, encodedByteCount),
                IStreamDispatchLease leased => leased.DispatchAcquiredAsync(payload, encodedByteCount),
                IStreamConsumptionAwareDispatcher aware => aware.DispatchAsync(payload, encodedByteCount),
                _ => dispatcher.DispatchAsync(payload)
            };
            if (dispatch.IsCompletedSuccessfully)
            {
                dispatch.GetAwaiter().GetResult();
                return ValueTask.CompletedTask;
            }
            pending = true;
            return AwaitConsumerOperationAsync(dispatch);
        }
        finally
        {
            if (!pending)
                ReleaseConsumerOperation();
        }
    }

    private async ValueTask AwaitConsumerOperationAsync(ValueTask dispatch)
    {
        try { await dispatch.ConfigureAwait(false); }
        finally { ReleaseConsumerOperation(); }
    }

    private ValueTask DecodeAndDispatchAcquired(
        IStreamDispatcher dispatcher,
        ReadOnlySequence<byte> payload,
        int encodedByteCount,
        Func<ReadOnlySequence<byte>, PreAdmissionDecodedPayload> decoder)
    {
        PreAdmissionDecodedPayload decoded;
        try
        {
            decoded = decoder(payload);
        }
        catch
        {
            DiscardUndeliveredCompressedItem(encodedByteCount);
            throw;
        }

        if (decoded.Owner is null)
        {
            DiscardUndeliveredCompressedItem(encodedByteCount);
            return ValueTask.CompletedTask;
        }

        try
        {
            var dispatch = DispatchAttachedAcquired(dispatcher, decoded.Payload, encodedByteCount);
            if (dispatch.IsCompletedSuccessfully)
            {
                decoded.Dispose();
                return ValueTask.CompletedTask;
            }
            return AwaitDecodedDispatchAsync(dispatch, decoded);
        }
        catch
        {
            decoded.Dispose();
            throw;
        }
    }

    private void DiscardUndeliveredCompressedItem(int encodedByteCount)
    {
        try { NotifyBytesConsumed(encodedByteCount); }
        finally { ReleaseConsumerOperation(); }
    }

    private static async ValueTask AwaitDecodedDispatchAsync(
        ValueTask dispatch,
        PreAdmissionDecodedPayload decoded)
    {
        try { await dispatch.ConfigureAwait(false); }
        finally { decoded.Dispose(); }
    }

    internal void CompleteAttachedDispatcher(IStreamDispatcher? dispatcher, Exception? exception)
    {
        if (dispatcher is null)
            return;
        try { dispatcher.Complete(exception); }
        finally { ReleaseConsumerOperation(); }
    }
}
