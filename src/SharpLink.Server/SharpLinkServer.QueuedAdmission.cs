namespace SharpLink.Server;

internal sealed partial class SharpLinkServer
{
    private bool TryCopyQueuedAdmissionPayload(
        ReadOnlySequence<byte> payload,
        ProtocolV2FrameFlags flags,
        out QueuedAdmissionPayload retainedPayload)
    {
        if ((flags & ProtocolV2FrameFlags.Compressed) == 0)
        {
            retainedPayload = new QueuedAdmissionPayload(CopyAdmissionPayload(payload));
            return true;
        }

        if (TryCopyCompressedAdmissionPayload(payload, out var compressed))
        {
            retainedPayload = new QueuedAdmissionPayload(compressed);
            return true;
        }

        retainedPayload = default;
        return false;
    }

    private void ReserveQueuedAdmissionRequestStreams(
        ServerConnectionState connection,
        long requestId,
        int clientStreamCount,
        ServerCallCancellationState callState,
        QueuedAdmissionPayload retainedPayload,
        bool retainUntilLocalCompletion = false)
    {
        if (clientStreamCount == 0)
            return;

        try
        {
            ReservePreAdmissionRequestStreamsCore(
                connection, requestId, clientStreamCount, callState, retainUntilLocalCompletion);
        }
        catch
        {
            // The caller still owns the buffer until it starts the queued continuation.
            retainedPayload.Release(_runtimeContext.Buffers);
            throw;
        }
    }

    private async Task AwaitOneWayAdmissionAsync(
        ValueTask<AdmissionDecision> admissionTask,
        QueuedAdmissionPayload retainedPayload,
        ServerConnectionState connection,
        long requestId,
        ProtocolV2FrameFlags flags,
        StripedLongMap<ServerCallCancellationState> requestCancellationMap,
        CancellationToken serverLoopToken,
        NStudyMethodFacts facts,
        ServerCallCancellationState callState,
        AdmissionProgram admissionProgram,
        NStudyServerBindings.Use binding,
        CancellationToken moduleCancellation)
    {
        var transferred = false;
        try
        {
            AdmissionDecision decision;
            try
            {
                decision = await admissionTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                decision = CreateAdmissionCancellationDecision(callState);
            }
            if (!decision.IsAcquired)
            {
                _ = RejectAdmission(connection.Session, requestId, decision, oneWay: true);
                return;
            }

            callState.AttachAdmissionLease(decision.Lease!);
            if (!binding.CanPrepareDispatch())
                return;
            var dispatchTask = DispatchAdmittedOneWayRpc(
                moduleCancellation,
                facts,
                binding,
                connection,
                requestId,
                flags,
                retainedPayload.Payload,
                requestCancellationMap,
                serverLoopToken,
                admissionProgram,
                callState, true, retainedPayload.Compressed);
            transferred = true;
            if (!dispatchTask.IsCompletedSuccessfully)
                await dispatchTask.ConfigureAwait(false);
        }
        finally
        {
            retainedPayload.Release(_runtimeContext.Buffers);
            if (!transferred)
            {
                try { DrainRejectedOneWayStreams(connection.Session, requestId, facts.Descriptor.ClientStreamCount); }
                finally { ReleaseAdmissionCallState(requestCancellationMap, requestId, callState); }
            }
        }
    }

    private async ValueTask AwaitRpcAdmissionAsync(
        ValueTask<AdmissionDecision> admissionTask,
        QueuedAdmissionPayload retainedPayload,
        ServerConnectionState connection,
        long requestId,
        ProtocolV2FrameFlags flags,
        StripedLongMap<ServerCallCancellationState> requestCancellationMap,
        CancellationToken serverLoopToken,
        ServerCallCancellationState callState,
        AdmissionProgram admissionProgram,
        NStudyServerBindings.Use binding,
        NStudyMethodFacts facts,
        CancellationToken moduleCancellation)
    {
        var transferred = false;
        try
        {
            AdmissionDecision decision;
            try
            {
                decision = await admissionTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                decision = CreateAdmissionCancellationDecision(callState);
            }
            if (!decision.IsAcquired)
            {
                await RejectAdmission(
                    connection.Session,
                    requestId,
                    decision,
                    oneWay: false,
                    callState: callState,
                    cancellationToken: connection.ConnectionToken).ConfigureAwait(false);
                return;
            }

            callState.AttachAdmissionLease(decision.Lease!);
            if (!binding.CanPrepareDispatch())
            {
                await PublishAdmissionError(connection.Session, requestId, callState, NStudyBindingRetiredError(),
                    connection.ConnectionToken).ConfigureAwait(false);
                return;
            }
            var dispatchTask = DispatchAdmittedRpcAsync(
                moduleCancellation,
                facts,
                binding,
                connection,
                requestId,
                flags,
                retainedPayload.Payload,
                requestCancellationMap,
                serverLoopToken,
                admissionProgram,
                callState, true, retainedPayload.Compressed);
            transferred = true;
            retainedPayload.Compressed?.Dispose();
            if (!TryConsumeCompletedDispatch(dispatchTask))
                await dispatchTask.ConfigureAwait(false);
        }
        finally
        {
            retainedPayload.Release(_runtimeContext.Buffers);
            if (!transferred)
                ReleasePendingAdmissionState(connection.Session, requestCancellationMap, requestId, callState);
        }
    }

    // The plain writer moves to one continuation and is returned in its finally.
    // Only compressed dispatch can lend a use to a detached decoder.
    private readonly struct QueuedAdmissionPayload
    {
        private readonly IRpcByteBufferWriter? _plainOwner;

        internal QueuedAdmissionPayload(IRpcByteBufferWriter owner) => _plainOwner = owner;

        internal QueuedAdmissionPayload(ServerRetainedAdmissionPayload owner) => Compressed = owner;

        internal ServerRetainedAdmissionPayload? Compressed { get; }

        internal ReadOnlySequence<byte> Payload => _plainOwner is { } owner
            ? new ReadOnlySequence<byte>(owner.WrittenMemory)
            : Compressed!.Payload;

        internal void Release(SharpLinkBufferWriterPool pool)
        {
            if (_plainOwner is { } owner)
                pool.Return(owner);
            else
                Compressed!.Dispose();
        }
    }
}
