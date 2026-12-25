using System.Runtime.CompilerServices;

namespace SharpLink.Server;

internal sealed partial class SharpLinkServer
{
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
