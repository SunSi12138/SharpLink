using System.Runtime.CompilerServices;

namespace SharpLink.Server;

internal sealed partial class SharpLinkServer
{
    private ValueTask FinishFailedOneWayDispatch(
        Exception serviceFailure,
        ServerCallCancellationState? callState,
        long requestId,
        StripedLongMap<ServerCallCancellationState> requestCancellationMap,
        ServerConnectionState connection,
        SharpLinkCallContextSnapshot callContext,
        RpcMethodDescriptor method,
        RpcDeadline deadline,
        CancellationToken serverLoopToken,
        CancellationToken invokeToken,
        ServerDispatchPermit requestPermit)
    {
        Exception? failure = null;
        try
        {
            var session = connection.Session;
            DrainFailedOneWayStreams(session, requestId, method.ClientStreamCount);
            if (TryClaimCallCompletion(callState, deadline, serverLoopToken))
            {
                LogOnewayRpcDispatchFailed(_logger, MapServiceException(
                    serviceFailure, callContext, session, method, requestId, invokeToken));
            }
        }
        catch (Exception exception) { failure = exception; }

        // The queued caller transfers ownership when dispatch returns. Report
        // faults on the receipt so that it cannot dispose this generation twice.
        try { ReleaseOneWayDispatchResources(callState, requestId, requestCancellationMap, connection, requestPermit); }
        catch (Exception exception) { failure = CombineTerminalExceptions(failure, exception); }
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
