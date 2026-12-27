using System.Runtime.CompilerServices;

namespace SharpLink.Server;

internal sealed partial class SharpLinkServer
{
    // Once a call state can be rented again, no synchronous exception may send
    // the queued caller back through its pre-transfer cleanup.
    private ValueTask RejectOneWayReservation(
        ServerCallAdmissionResult admission, RpcSession session, long requestId, int clientStreamCount,
        StripedLongMap<ServerCallCancellationState> requestCancellationMap, ServerCallCancellationState? callState)
    {
        try
        {
            try { DrainRejectedOneWayStreams(session, requestId, clientStreamCount); }
            finally
            {
                if (callState is not null)
                    ReleaseAdmissionCallState(requestCancellationMap, requestId, callState);
            }
            Interlocked.Increment(ref _rejectedOneWayCalls);
            if (admission is ServerCallAdmissionResult.PerConnectionCapacityExhausted or
                ServerCallAdmissionResult.ServerCapacityExhausted)
            {
                var reason = GetCallCapacityExhaustionReason(admission);
                SharpLinkTelemetry.RecordResourceExhausted("server", reason);
                LogOnewayRpcResourceExhausted(_logger, reason);
            }
            return ValueTask.CompletedTask;
        }
        catch (Exception exception) { return ValueTask.FromException(exception); }
    }

    private ValueTask FinishUnactivatedOneWayDispatch(
        ServerCallCancellationState? callState, long requestId,
        StripedLongMap<ServerCallCancellationState> requestCancellationMap,
        ServerConnectionState connection, ServerDispatchPermit requestPermit, int clientStreamCount,
        ServerRetainedAdmissionPayload? retainedPayload, IRpcByteBufferWriter? decodedOwner,
        Exception? error = null, bool queued = false, string? exhaustionReason = null)
    {
        var decodeFailed = error is SharpLinkException { Code: SharpLinkErrorCode.DataLoss or SharpLinkErrorCode.Internal };
        var failure = decodeFailed || error is OperationCanceledException ? null : error;
        try { retainedPayload?.Dispose(); }
        catch (Exception exception) { failure = CombineTerminalExceptions(failure, exception); }
        try { connection.Session.ReturnDecodedPayload(decodedOwner); }
        catch (Exception exception) { failure = CombineTerminalExceptions(failure, exception); }
        try { requestPermit.ReleaseDecodeResources(); }
        catch (Exception exception) { failure = CombineTerminalExceptions(failure, exception); }
        try
        {
            if (decodeFailed || exhaustionReason is not null)
            {
                Interlocked.Increment(ref _rejectedOneWayCalls);
                if (exhaustionReason is not null)
                    LogOnewayRpcResourceExhausted(_logger, exhaustionReason);
                else
                    LogOnewayRpcDispatchFailed(_logger, error!);
            }
        }
        catch (Exception exception) { failure = CombineTerminalExceptions(failure, exception); }
        try { DrainFailedOneWayStreams(connection.Session, requestId, clientStreamCount); }
        catch (Exception exception) { failure = CombineTerminalExceptions(failure, exception); }
        try { ReleaseOneWayDispatchResources(callState, requestId, requestCancellationMap, connection, requestPermit); }
        catch (Exception exception) { failure = CombineTerminalExceptions(failure, exception); }

        // The request loop must see a direct protocol violation synchronously,
        // even if a secondary cleanup failure was collected above.
        if (!queued && error is not null && (error is SharpLinkException { Code: SharpLinkErrorCode.ProtocolViolation } ||
            (!decodeFailed && ReferenceEquals(failure, error))))
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error);
        return failure is null ? ValueTask.CompletedTask : ValueTask.FromException(failure);
    }

    private ValueTask FinishFailedOneWayDispatch(
        Exception dispatchFailure,
        ServerCallCancellationState? callState,
        long requestId,
        StripedLongMap<ServerCallCancellationState> requestCancellationMap,
        ServerConnectionState connection,
        SharpLinkCallContextSnapshot? callContext,
        RpcMethodDescriptor method,
        RpcDeadline deadline,
        CancellationToken serverLoopToken,
        CancellationToken invokeToken,
        ServerDispatchPermit requestPermit,
        bool queued)
    {
        // A transport endpoint can fail before a context exists. Preserve that
        // setup error for the request observer without invoking the service mapper.
        Exception? failure = callContext is null ? dispatchFailure : null;
        try
        {
            var session = connection.Session;
            DrainFailedOneWayStreams(session, requestId, method.ClientStreamCount);
            if (callContext is not null && TryClaimCallCompletion(callState, deadline, serverLoopToken))
            {
                LogOnewayRpcDispatchFailed(_logger, MapServiceException(
                    dispatchFailure, callContext, session, method, requestId, invokeToken));
            }
        }
        catch (Exception exception) { failure = CombineTerminalExceptions(failure, exception); }

        // The queued caller transfers ownership when dispatch returns. Report
        // faults on the receipt so that it cannot dispose this generation twice.
        try { ReleaseOneWayDispatchResources(callState, requestId, requestCancellationMap, connection, requestPermit); }
        catch (Exception exception) { failure = CombineTerminalExceptions(failure, exception); }
        if (!queued && callContext is null)
        {
            // Keep direct protocol violations visible to the connection-close boundary.
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(
                PreserveSetupProtocolViolation(dispatchFailure, failure!));
        }
        return failure is null ? ValueTask.CompletedTask : ValueTask.FromException(failure);
    }

    private ValueTask AwaitOneWayDispatchAsync(
        ValueTask invokeTask,
        ServerCallCancellationState callState,
        long requestId,
        StripedLongMap<ServerCallCancellationState> requestCancellationMap,
        ServerConnectionState connection,
        SharpLinkCallContextSnapshot callContext,
        RpcSession session,
        RpcMethodDescriptor method,
        CancellationToken cancellationToken,
        ServerDispatchPermit requestPermit)
        => requestPermit.HeapOwner is { } heapOwner
            ? AwaitOneWayDispatchCoreAsync(
                invokeTask, callState, requestId, requestCancellationMap, connection,
                callContext, session, method, cancellationToken, heapOwner)
            : AwaitOneWayDispatchCoreAsync(
                invokeTask, callState, requestId, requestCancellationMap, connection,
                callContext, session, method, cancellationToken, requestPermit);

    // Keep heap-backed suspensions at one permit reference. Inline rentals
    // retain their connection and exact generation until the handler finishes.
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask AwaitOneWayDispatchCoreAsync<TOwner>(
        ValueTask invokeTask,
        ServerCallCancellationState callState,
        long requestId,
        StripedLongMap<ServerCallCancellationState> requestCancellationMap,
        ServerConnectionState connection,
        SharpLinkCallContextSnapshot callContext,
        RpcSession session,
        RpcMethodDescriptor method,
        CancellationToken cancellationToken,
        TOwner requestPermit)
        where TOwner : IDispatchPermitCarrier
    {
        try
        {
            await invokeTask.ConfigureAwait(false);
            if (callContext is SharpLinkServerInvocationContext
                {
                    Status: SharpLinkInvocationStatus.Pending
                } interceptorContext)
                interceptorContext.Status = SharpLinkInvocationStatus.Succeeded;
            DrainCompletedOneWayStreams(session, requestId, method.ClientStreamCount);
            TryClaimCallCompletion(callState);
        }
        catch (Exception ex)
        {
            DrainCompletedOneWayStreams(session, requestId, method.ClientStreamCount);
            if (TryClaimCallCompletion(callState))
            {
                LogOnewayRpcDispatchFailed(_logger, MapServiceException(
                    ex, callContext, session, method, requestId, cancellationToken));
            }
        }
        finally
        {
            DrainCompletedOneWayStreams(session, requestId, method.ClientStreamCount);
            ReleaseOneWayDispatchResources(
                callState,
                requestId,
                requestCancellationMap,
                connection,
                requestPermit.AsDispatchPermit());
        }
    }
}
