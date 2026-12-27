using System.Runtime.CompilerServices;

namespace SharpLink.Server;

internal sealed partial class SharpLinkServer
{
    private bool TryCopyQueuedAdmissionPayload(
        ReadOnlySequence<byte> payload,
        ProtocolV2FrameFlags flags,
        bool canUsePlainOwner,
        SharpLinkMetadata? metadata,
        out QueuedAdmissionPayload owner)
    {
        if (canUsePlainOwner && metadata is null)
        {
            owner = new QueuedAdmissionPayload(CopyAdmissionPayload(payload));
            return true;
        }

        // The same retained owner still protects compression and carries the #1220
        // snapshot on eligible metadata calls. No extra field in the queued state.
        if (TryCopyAdmissionPayload(payload, flags, out var retained, metadata))
        {
            owner = new QueuedAdmissionPayload(retained!);
            return true;
        }

        owner = default;
        return false;
    }

    internal Exception? TryReserveQueuedAdmissionRequestStreams(
        ServerConnectionState connection,
        long requestId,
        int clientStreamCount,
        ServerCallCancellationState callState,
        QueuedAdmissionPayload owner,
        bool retainUntilLocalCompletion = false)
    {
        if (clientStreamCount == 0)
            return null;

        try
        {
            ReservePreAdmissionRequestStreamsCore(
                connection, requestId, clientStreamCount, callState, retainUntilLocalCompletion);
            return null;
        }
        catch (Exception failure)
        {
            return RollBackQueuedSetup(callState, failure, owner,
                ServerCallCancellationReason.PreAdmissionStreamResourceExhausted);
        }
    }

    // Until handoff, even a failed copy or observer setup has a single-consumer
    // admission receipt. Return every teardown error to the caller that joins it.
    private Exception RollBackQueuedSetup(
        ServerCallCancellationState callState, Exception failure, QueuedAdmissionPayload? owner = null,
        ServerCallCancellationReason reason = ServerCallCancellationReason.AdmissionResourceExhausted)
    {
        try { owner?.Release(_runtimeContext.Buffers); }
        catch (Exception exception) { failure = CombineTerminalExceptions(failure, exception); }
        try { callState.CancelFailedQueuedReservation(reason); }
        catch (Exception exception) { failure = CombineTerminalExceptions(failure, exception); }
        return failure;
    }

    private static void ReleaseQueuedInput(ref AdmissionStateKernel? inputOwner)
    {
        var kernel = inputOwner;
        inputOwner = null;
        kernel?.EndQueuedInput();
    }

    // The request loop consumes this receipt exactly once, even when the
    // queued dispatch has already completed by the time it checks the result.
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask AwaitOneWayAdmissionAsync(
        ValueTask<AdmissionDecision> admissionTask,
        QueuedAdmissionPayload retainedPayload,
        ServerConnectionState connection,
        long requestId,
        ProtocolV2FrameFlags flags,
        StripedLongMap<ServerCallCancellationState> requestCancellationMap,
        CancellationToken serverLoopToken,
        PreparedMethodFacts facts,
        ServerCallCancellationState callState,
        AdmissionProgram admissionProgram,
        ServerPreparedBindings.Use binding,
        CancellationToken moduleCancellation)
    {
        var transferred = false;
        var inputOwner = facts.Descriptor.ClientStreamCount == 0 ? null : admissionProgram.Kernel;
        inputOwner?.BeginQueuedInput();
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
                ref inputOwner, callState, true, retainedPayload.Retained);
            transferred = true;
            ReleaseQueuedInput(ref inputOwner);
            if (!TryConsumeCompletedDispatch(dispatchTask))
                await dispatchTask.ConfigureAwait(false);
        }
        finally
        {
            try { retainedPayload.Release(_runtimeContext.Buffers); }
            finally
            {
                if (!transferred)
                {
                    try { DrainRejectedOneWayStreams(connection.Session, requestId, facts.Descriptor.ClientStreamCount); }
                    finally
                    {
                        try { ReleaseAdmissionCallState(requestCancellationMap, requestId, callState); }
                        finally { ReleaseQueuedInput(ref inputOwner); }
                    }
                }
            }
        }
    }

    // Either the request loop or QueuedRpcResume owns this receipt.
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    internal async ValueTask AwaitRpcAdmissionAsync(
        ValueTask<AdmissionDecision> admissionTask,
        QueuedAdmissionPayload retainedPayload,
        ServerConnectionState connection,
        long requestId,
        ProtocolV2FrameFlags flags,
        StripedLongMap<ServerCallCancellationState> requestCancellationMap,
        CancellationToken serverLoopToken,
        ServerCallCancellationState callState,
        AdmissionProgram admissionProgram,
        ServerPreparedBindings.Use binding,
        PreparedMethodFacts facts,
        CancellationToken moduleCancellation)
    {
        var transferred = false;
        var generation = callState.CaptureLease(requestId).Generation;
        var inputOwner = facts.Descriptor.ClientStreamCount == 0 ? null : admissionProgram.Kernel;
        inputOwner?.BeginQueuedInput();
        Exception? failure;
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
            if (decision.IsAcquired && !decision.HasBoundLogicalPermit)
                callState.AttachAdmissionLease(decision.Lease!);
            if (!decision.IsAcquired)
            {
                await RejectAdmission(
                    connection.Session,
                    requestId,
                    decision,
                    oneWay: false,
                    callState: callState,
                    cancellationToken: connection.ConnectionToken).ConfigureAwait(false);
            }
            else if (!binding.CanPrepareDispatch())
            {
                await PublishAdmissionError(connection.Session, requestId, callState, PreparedBindingRetiredError(),
                    connection.ConnectionToken).ConfigureAwait(false);
            }
            else
            {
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
                    ref inputOwner, callState, true, retainedPayload.Retained);
                transferred = true;
                ReleaseQueuedInput(ref inputOwner);
                if ((flags & ProtocolV2FrameFlags.Compressed) != 0)
                    retainedPayload.Retained!.Dispose();
                if (!TryConsumeCompletedDispatch(dispatchTask))
                    await dispatchTask.ConfigureAwait(false);
            }
            failure = null;
        }
        catch (Exception error) { failure = error; }

        // Only carry failures after the final await. Payload return can reenter
        // the pool and must precede the generation check even on dispatch failure.
        try { retainedPayload.Release(_runtimeContext.Buffers); }
        catch (Exception error) { failure = AppendQueuedCleanupFailure(failure, error); }
        if (!transferred)
        {
            if (callState.TryAcquire(requestId, generation))
            {
                try { ReleasePendingAdmissionState(connection.Session, requestCancellationMap, requestId, callState); }
                catch (Exception error) { failure = AppendQueuedCleanupFailure(failure, error); }
                try { callState.ReleaseUse(); }
                catch (Exception error) { failure = AppendQueuedCleanupFailure(failure, error); }
            }
            try { ReleaseQueuedInput(ref inputOwner); }
            catch (Exception error) { failure = AppendQueuedCleanupFailure(failure, error); }
        }
        if (failure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
    }

    // Only concatenate lists we created at this boundary. An aggregate thrown by
    // application code is a single original failure with its own dispatch identity.
    private sealed class DispatchCleanupFailures(IEnumerable<Exception> errors) : AggregateException(errors) { }

    private static Exception AppendQueuedCleanupFailure(Exception? failure, Exception error)
        => failure switch
        {
            null => error,
            DispatchCleanupFailures prior => new DispatchCleanupFailures(prior.InnerExceptions.Append(error)),
            _ => PreserveSetupProtocolViolation(failure, new DispatchCleanupFailures([failure, error]))
        };
}

// The value moves through the existing queued handoff with one reference. A raw
// writer is never shared with a decoder; only the original retained owner can be.
internal readonly struct QueuedAdmissionPayload
{
    private readonly object? _owner;

    internal QueuedAdmissionPayload(IRpcByteBufferWriter writer) => _owner = writer;
    internal QueuedAdmissionPayload(ServerRetainedAdmissionPayload retained) => _owner = retained;

    internal ServerRetainedAdmissionPayload? Retained => _owner as ServerRetainedAdmissionPayload;

    internal ReadOnlySequence<byte> Payload => _owner is IRpcByteBufferWriter writer
        ? new ReadOnlySequence<byte>(writer.WrittenMemory)
        : ((ServerRetainedAdmissionPayload)_owner!).Payload;

    internal void Release(SharpLinkBufferWriterPool pool)
    {
        if (_owner is IRpcByteBufferWriter writer)
            pool.Return(writer);
        else
            ((ServerRetainedAdmissionPayload)_owner!).Dispose();
    }
}
