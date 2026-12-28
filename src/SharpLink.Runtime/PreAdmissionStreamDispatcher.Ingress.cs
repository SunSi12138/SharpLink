namespace SharpLink.Runtime;

internal sealed partial class PreAdmissionStreamDispatcher
{
    public ValueTask DispatchAsync(ReadOnlySequence<byte> payload)
        => DispatchAsync(payload, Math.Max(1, checked((int)payload.Length)));

    public ValueTask DispatchAsync(ReadOnlySequence<byte> payload, int encodedByteCount)
        => Receive(payload, encodedByteCount, compressed: false);

    internal ValueTask DispatchCompressedAsync(ReadOnlySequence<byte> wirePayload, int originalByteCount)
        => Receive(wirePayload, originalByteCount, compressed: true);

    // Both representations use the same FIFO and the same element budget. A
    // compressed item's retained byte cost differs from its receive-window debit.
    private ValueTask Receive(ReadOnlySequence<byte> payload, int encodedByteCount, bool compressed)
    {
        var retainedBytes = checked((int)payload.Length);
        if (!compressed)
            retainedBytes = Math.Max(1, retainedBytes);

        while (true)
        {
            RetentionPolicy policy;
            Func<ReadOnlySequence<byte>, PreAdmissionDecodedPayload>? decoder;
            IStreamDispatcher? active;
            bool discard;
            lock (_gate)
            {
                policy = _retentionPolicy;
                discard = SelectReceiverLocked(out active, out decoder);
            }

            if (discard)
            {
                NotifyBytesConsumed(encodedByteCount);
                return ValueTask.CompletedTask;
            }
            if (active is not null)
                return Deliver(active, payload, encodedByteCount, compressed, decoder);
            if (compressed && decoder is null)
            {
                NotifyBytesConsumed(encodedByteCount);
                throw new InvalidOperationException("The inbound stream mailbox has no compressed-frame decoder.");
            }

            // Reservation and copying can run user code. Revalidate the policy,
            // phase and receiver after either operation, outside their callbacks.
            IRpcByteBufferWriter? owner = null;
            var reserved = false;
            try
            {
                reserved = policy.ReserveBytes(retainedBytes);
                if (reserved)
                {
                    owner = buffers.Rent(retainedBytes);
                    foreach (var segment in payload)
                        owner.Write(segment.Span);
                }
            }
            catch
            {
                try
                {
                    if (owner is not null)
                        buffers.Return(owner);
                    if (reserved)
                        policy.ReleaseBytes(retainedBytes);
                }
                finally { NotifyBytesConsumed(encodedByteCount); }
                throw;
            }

            bool retry;
            var buffered = false;
            lock (_gate)
            {
                retry = !ReferenceEquals(policy, _retentionPolicy);
                active = null;
                if (!retry)
                {
                    discard = SelectReceiverLocked(out active, out decoder);
                    if (owner is not null && !discard && active is null)
                    {
                        var count = (_items?.Count ?? 0) + _replayedDuringAttach;
                        if (count >= MaxBufferedElements || !CanRetainLocked(policy, retainedBytes))
                        {
                            _completed = true;
                            _completion = count >= MaxBufferedElements
                                ? CreateElementCapacityException()
                                : CreateRetentionCapacityException(policy.MaxRetainedBytes);
                        }
                        else
                        {
                            (_items ??= new Queue<BufferedItem>()).Enqueue(new BufferedItem(
                                owner, retainedBytes, encodedByteCount, policy.ReleaseBytes, compressed));
                            _retainedBytes += retainedBytes;
                            buffered = true;
                        }
                    }
                }
            }

            if (buffered)
            {
                Volatile.Read(ref s_bufferedItemObserverForTests)?.Invoke(_requestId, _streamId, compressed);
                return ValueTask.CompletedTask;
            }

            // The caller retains the original sequence through completion. If
            // activation won during the copy, return the speculative owner once.
            if (owner is not null)
            {
                try
                {
                    buffers.Return(owner);
                    policy.ReleaseBytes(retainedBytes);
                }
                catch
                {
                    try { NotifyBytesConsumed(encodedByteCount); }
                    finally
                    {
                        if (active is not null)
                            ReleaseConsumerOperation();
                    }
                    throw;
                }
            }
            if (retry)
                continue;
            if (active is not null)
                return Deliver(active, payload, encodedByteCount, compressed, decoder);

            NotifyBytesConsumed(encodedByteCount);
            if (!discard)
                policy.CapacityExceeded();
            return ValueTask.CompletedTask;
        }
    }

    private bool SelectReceiverLocked(out IStreamDispatcher? receiver,
        out Func<ReadOnlySequence<byte>, PreAdmissionDecodedPayload>? decoder)
    {
        decoder = _decodeCompressed;
        receiver = null;
        if (_completed || IsDrainingLocked || _retireRequested)
            return true;
        if (_phase == InboundStreamPhase.Active && !_activating)
        {
            receiver = _consumer;
            _activeConsumerOperations++;
        }
        return false;
    }

    private ValueTask Deliver(IStreamDispatcher receiver, ReadOnlySequence<byte> payload, int encodedByteCount,
        bool compressed, Func<ReadOnlySequence<byte>, PreAdmissionDecodedPayload>? decoder)
    {
        if (!compressed)
            return DispatchAttachedAcquired(receiver, payload, encodedByteCount);
        if (decoder is not null)
            return DecodeAndDispatchAcquired(receiver, payload, encodedByteCount, decoder);

        DiscardUndeliveredCompressedItem(encodedByteCount);
        throw new InvalidOperationException("The inbound stream mailbox has no compressed-frame decoder.");
    }
}
