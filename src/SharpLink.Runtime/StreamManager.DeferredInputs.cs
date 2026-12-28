namespace SharpLink.Runtime;

internal sealed partial class StreamManager
{
    internal void ReservePreAdmissionStreams(
        long requestId,
        int streamCount,
        SharpLinkBufferWriterPool buffers,
        Func<int, bool> reserveBytes,
        Action<int> releaseBytes,
        Action capacityExceeded,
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
                new PreAdmissionStreamDispatcher(
                    buffers,
                    reserveBytes,
                    releaseBytes,
                    capacityExceeded,
                    decodeCompressed,
                    retainUntilLocalCompletion,
                    retainedInputOwner: retainedInputOwner));
        }
    }

    /// <summary>
    /// Transitions already-installed inbound routes to discard mode without creating a route when
    /// no stable route exists. This is the local-completion path for OneWay calls.
    /// </summary>
    internal void AbandonExistingRequestStreams(long requestId, int streamCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(streamCount);
        var routes = Volatile.Read(ref _dispatchersByRequestId);
        if (routes is null || !routes.TryGetValue(requestId, out var request))
            return;
        AbandonInputs(requestId, request, streamCount, installMissing: false);
    }

    internal void DrainRejectedRequestStreams(long requestId, int streamCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(streamCount);
        if (streamCount == 0 || IsTerminated)
            return;

        // A callback from the first input may replace the entire request. Keep
        // every sibling and fallback discard route bound to the same generation.
        var routes = GetOrCreateDispatchersByRequestId();
        var request = BeginRegistration(routes, requestId);
        try
        {
            AbandonInputs(requestId, request, streamCount, installMissing: true);
        }
        finally
        {
            request.RemoveIfEmpty(routes, requestId, endRegistration: true);
        }
    }

    private void AbandonInputs(long requestId, RequestDispatchers request, int count, bool installMissing)
    {
        var inputs = request.CaptureInputsForAbandonment(count);
        List<Exception>? failures = null;
        for (var index = 0; index < inputs.Length; index++)
        {
            var captured = inputs[index];
            try
            {
                if (captured.StreamId == 0)
                {
                    var streamId = checked((ushort)(index + 1));
                    if (installMissing && request.CanReserveRoute(streamId, ignoreExisting: true, out _))
                        RegisterNewRoute(requestId, streamId, new DiscardingStreamDispatcher(),
                            ignoreExisting: true, request);
                    continue;
                }

                AbandonCapturedInput(requestId, request, captured, ref failures);
            }
            catch (Exception failure)
            {
                (failures ??= []).Add(failure);
            }
        }
        ThrowCompletionFailures(failures);
    }

    private void AbandonCapturedInput(long requestId, RequestDispatchers request,
        RequestDrainEntry captured, ref List<Exception>? failures)
    {
        if (captured.Entry.Dispatcher is not PreAdmissionStreamDispatcher mailbox ||
            !captured.Entry.TryAcquire())
            return;

        bool abandon;
        bool peerTerminal;
        try
        {
            abandon = mailbox.TryBeginRouteAbandon();
            peerTerminal = captured.Entry.PeerTerminalReceived;
        }
        finally
        {
            // Refund and disposal callbacks may synchronously join the parent.
            try { captured.Entry.Release(); }
            catch (Exception failure) { (failures ??= []).Add(failure); }
        }

        try
        {
            if (abandon)
                mailbox.FinishRouteAbandon();
        }
        catch (Exception failure) { (failures ??= []).Add(failure); }
        finally
        {
            if (peerTerminal)
                Unregister(requestId, captured.StreamId, request, captured.Entry);
        }
    }

    internal bool TryDispatchPreAdmissionCompressed(
        long requestId,
        ushort streamId,
        ReadOnlySequence<byte> wirePayload,
        int originalByteCount,
        out ValueTask dispatch)
        => TryDispatchPreAdmissionCompressed(
            requestId, streamId, wirePayload, originalByteCount, out dispatch, out _);

    internal bool TryDispatchPreAdmissionCompressed(
        long requestId,
        ushort streamId,
        ReadOnlySequence<byte> wirePayload,
        int originalByteCount,
        out ValueTask dispatch,
        out bool hasRoute)
    {
        var dispatchersByRequestId = Volatile.Read(ref _dispatchersByRequestId);
        if (dispatchersByRequestId is null ||
            !dispatchersByRequestId.TryGetValue(requestId, out var requestDispatchers) ||
            !requestDispatchers.TryAcquire(streamId, out var entry))
        {
            dispatch = default;
            hasRoute = false;
            return false;
        }

        hasRoute = true;
        var pending = false;
        try
        {
            ThrowIfPeerTerminal(entry);
            if (entry.Dispatcher is PreAdmissionStreamDispatcher preAdmission &&
                (preAdmission.HasCompressedDecoder || preAdmission.IsDiscarding))
            {
                _acceptBytes?.Invoke(requestId, streamId, originalByteCount);
                ValueTask received;
                try
                {
                    received = preAdmission.DispatchCompressedAsync(wirePayload, originalByteCount);
                }
                catch (SharpLinkException exception) when (
                    exception.Code is SharpLinkErrorCode.DataLoss or SharpLinkErrorCode.Internal)
                {
                    // Report a provider failure after handing the accounted frame back to the
                    // caller. Its mailbox already returned the bytes; do not drain it twice.
                    dispatch = ValueTask.FromException(exception);
                    return true;
                }
                dispatch = CompleteDispatch(ref pending, entry, received);
                return true;
            }
            if (entry.Dispatcher is DiscardingStreamDispatcher discarding)
            {
                _acceptBytes?.Invoke(requestId, streamId, originalByteCount);
                dispatch = CompleteDispatch(ref pending,
                    entry,
                    discarding.DispatchAsync(wirePayload, originalByteCount));
                return true;
            }

            dispatch = default;
            return false;
        }
        finally
        {
            if (!pending)
                entry.Release();
        }
    }
}
