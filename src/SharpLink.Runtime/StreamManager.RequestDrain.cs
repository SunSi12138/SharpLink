namespace SharpLink.Runtime;

internal sealed partial class StreamManager
{
    internal void ReserveUnboundedPreAdmissionStreams(
        long requestId,
        int streamCount,
        SharpLinkBufferWriterPool buffers,
        Func<ReadOnlySequence<byte>, PreAdmissionDecodedPayload>? decodeCompressed = null,
        bool retainUntilLocalCompletion = false,
        StreamTerminalOwner retainedInputOwner = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(streamCount);
        for (var index = 1; index <= streamCount; index++)
        {
            Register(
                requestId,
                checked((ushort)index),
                PreAdmissionStreamDispatcher.CreateUnbounded(
                    buffers,
                    decodeCompressed,
                    retainUntilLocalCompletion,
                    retainedInputOwner));
        }
    }

    internal void CompleteRequestStreams(long requestId, Exception? exception)
    {
        var entries = TakeRequestDrainEntries(requestId);
        if (entries.Length != 0)
            CompleteRequestStreams(requestId, entries, exception);
    }

    internal void CompleteRequestStreams(long requestId, SharpLinkErrorCode code, string message)
    {
        var entries = TakeRequestDrainEntries(requestId);
        // Use the same atomic removal as other drains. A separate presence check
        // would race stream registration and could skip a receive route.
        if (entries.Length != 0)
            CompleteRequestStreams(requestId, entries, new SharpLinkException(code, message));
    }

    private void CompleteRequestStreams(long requestId, RequestDrainEntry[] entries, Exception? exception)
    {
        List<Exception>? failures = null;
        SignalRequestDrain(entries, exception, ref failures);
        FinalizeRequestDrain(requestId, entries, ref failures, mayHaveActiveDispatches: true);
        ThrowCompletionFailures(failures);
    }

    /// <summary>
    /// Removes every receive stream owned by one request and waits for StreamData dispatches that
    /// acquired their entries before removal. Callers may release request-owned Codec/module state
    /// only after this barrier completes.
    /// </summary>
    internal ValueTask CompleteRequestStreamsAfterDispatchesAsync(long requestId, Exception? exception)
    {
        var entries = TakeRequestDrainEntries(requestId);
        if (entries.Length == 0)
            return ValueTask.CompletedTask;

        List<Exception>? failures = null;
        SignalRequestDrain(entries, exception, ref failures);
        if (entries.All(static item => !item.Entry.HasActiveDispatches))
        {
            FinalizeRequestDrain(requestId, entries, ref failures);
            ThrowCompletionFailures(failures);
            return ValueTask.CompletedTask;
        }

        return AwaitRequestDispatchesAndFinalizeAsync(requestId, entries, failures);
    }

    private RequestDrainEntry[] TakeRequestDrainEntries(long requestId)
    {
        var dispatchersByRequestId = Volatile.Read(ref _dispatchersByRequestId);
        return dispatchersByRequestId is not null &&
            dispatchersByRequestId.TryRemove(requestId, out var requestDispatchers)
            ? requestDispatchers.TakeAllForDrain()
            : [];
    }

    private void SignalRequestDrain(RequestDrainEntry[] entries, Exception? exception, ref List<Exception>? failures)
    {
        SharpLinkTelemetry.AddActiveStreams(-entries.Length);
        Interlocked.Add(ref _activeStreamCount, -entries.Length);
        for (var index = 0; index < entries.Length; index++)
        {
            try
            {
                entries[index].Entry.Dispatcher.Complete(exception);
            }
            catch (Exception completionException)
            {
                (failures ??= []).Add(completionException);
            }
        }
    }

    private async ValueTask AwaitRequestDispatchesAndFinalizeAsync(
        long requestId,
        RequestDrainEntry[] entries,
        List<Exception>? failures)
    {
        for (var index = 0; index < entries.Length; index++)
            await entries[index].Entry.WaitForDispatchesDrainedAsync().ConfigureAwait(false);

        FinalizeRequestDrain(requestId, entries, ref failures);
        ThrowCompletionFailures(failures);
    }

    private void FinalizeRequestDrain(
        long requestId,
        RequestDrainEntry[] entries,
        ref List<Exception>? failures,
        bool mayHaveActiveDispatches = false)
    {
        for (var index = 0; index < entries.Length; index++)
        {
            var item = entries[index];
            try
            {
                // Leave the callback installed through Detach: a mailbox can still own raw
                // input or a child with buffered bytes, even if no peer EOF ever arrived.
                item.Entry.Detach();
            }
            catch (Exception detachException)
            {
                (failures ??= []).Add(detachException);
            }
            try
            {
                if (mayHaveActiveDispatches && item.Entry.HasActiveDispatches)
                {
                    // An already-acquired frame may be about to debit its first bytes.
                    // Its route owns the final WindowUpdate until the last lease releases.
                    item.Entry.AfterDispatchesDrained(() => PublishDeferredReceiveTerminal(requestId, item));
                }
                else
                    PublishReceiveTerminal(requestId, item.StreamId, item.Entry);
            }
            catch (Exception completionException)
            {
                (failures ??= []).Add(completionException);
            }
        }
    }

    private void PublishDeferredReceiveTerminal(long requestId, RequestDrainEntry entry)
    {
        try { PublishReceiveTerminal(requestId, entry.StreamId, entry.Entry); }
        catch (Exception exception) { _activeStreamCapacityExceeded?.Invoke(exception); }
    }
}
