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
        var entries = TakeRequestDrainEntries(requestId, exception);
        if (entries.Length != 0)
            CompleteRequestStreams(requestId, entries, exception);
    }

    internal void CompleteRequestStreams(
        long requestId, SharpLinkErrorCode code, string message, ushort detailCode = SharpLinkErrorDetails.Unspecified)
    {
        var routes = Volatile.Read(ref _dispatchersByRequestId);
        if (routes is null || !routes.TryRemove(requestId, out var requestDispatchers))
            return;

        // A pending registration needs the same error even if it is the only route.
        var error = new SharpLinkException(code, detailCode, message);
        var entries = requestDispatchers.TakeAllForDrain(error);
        if (entries.Length != 0)
            CompleteRequestStreams(requestId, entries, error);
    }

    // Snapshot up to two entries by value. The asynchronous join can outlive the
    // routing lock and must never consult a request's mutable named slots again.
    private struct RequestDrainEntries(int length)
    {
        private const int InlineCapacity = 2;

        [InlineArray(InlineCapacity)]
        private struct InlineEntries
        {
            private RequestDrainEntry _first;
        }

        private InlineEntries _inline;
        private readonly RequestDrainEntry[]? _many = length > InlineCapacity ? new RequestDrainEntry[length] : null;

        internal int Length { get; } = length;

        internal RequestDrainEntry this[int index]
        {
            readonly get => _many is not null ? _many[index] : _inline[index];
            set
            {
                if (_many is not null)
                    _many[index] = value;
                else
                    _inline[index] = value;
            }
        }

        internal readonly bool HasActiveDispatches
        {
            get
            {
                for (var index = 0; index < Length; index++)
                    if (this[index].Entry.HasActiveDispatches)
                        return true;
                return false;
            }
        }
    }

    private void CompleteRequestStreams(long requestId, in RequestDrainEntries entries, Exception? exception)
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
        var entries = TakeRequestDrainEntries(requestId, exception);
        if (entries.Length == 0)
            return ValueTask.CompletedTask;

        List<Exception>? failures = null;
        SignalRequestDrain(entries, exception, ref failures);
        if (!entries.HasActiveDispatches)
        {
            FinalizeRequestDrain(requestId, entries, ref failures);
            ThrowCompletionFailures(failures);
            return ValueTask.CompletedTask;
        }

        return AwaitRequestDispatchesAndFinalizeAsync(requestId, entries, failures);
    }

    private RequestDrainEntries TakeRequestDrainEntries(long requestId, Exception? exception)
    {
        var dispatchersByRequestId = Volatile.Read(ref _dispatchersByRequestId);
        return dispatchersByRequestId is not null &&
            dispatchersByRequestId.TryRemove(requestId, out var requestDispatchers)
            ? requestDispatchers.TakeAllForDrain(exception)
            : default;
    }

    private void SignalRequestDrain(in RequestDrainEntries entries, Exception? exception, ref List<Exception>? failures)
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
        RequestDrainEntries entries,
        List<Exception>? failures)
    {
        for (var index = 0; index < entries.Length; index++)
            await entries[index].Entry.WaitForDispatchesDrainedAsync().ConfigureAwait(false);

        FinalizeRequestDrain(requestId, entries, ref failures);
        ThrowCompletionFailures(failures);
    }

    private void FinalizeRequestDrain(
        long requestId,
        in RequestDrainEntries entries,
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
                    DeferReceiveTerminal(requestId, item);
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

    // Capture the request and route only when an outstanding dispatch needs the callback.
    private void DeferReceiveTerminal(long requestId, RequestDrainEntry entry)
        => entry.Entry.AfterDispatchesDrained(() => PublishDeferredReceiveTerminal(requestId, entry));

    private void PublishDeferredReceiveTerminal(long requestId, RequestDrainEntry entry)
    {
        try { PublishReceiveTerminal(requestId, entry.StreamId, entry.Entry); }
        catch (Exception exception)
        {
            try { _activeStreamCapacityExceeded?.Invoke(exception); }
            catch
            {
                // If reporting fails too, propagate the original terminal failure.
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(exception);
            }
        }
    }
}
