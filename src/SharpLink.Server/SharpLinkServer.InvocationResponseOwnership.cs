namespace SharpLink.Server;

internal sealed partial class SharpLinkServer
{
    private void ReleaseDispatchResources(
        ServerCallCancellationState? callState,
        long requestId,
        StripedLongMap<ServerCallCancellationState> requestCancellationMap,
        ServerConnectionState connection,
        ServerDispatchPermit requestPermit)
    {
        connection.Session.ReleaseResponseMetadata(requestId);
        if (requestPermit.IsReserved)
            requestPermit.ReleaseDecodeResources();
        if (callState is not null)
        {
            if (requestPermit.IsActive)
                requestPermit.TransferDecodedBytesTo(callState);
            requestCancellationMap.TryRemove(requestId, callState);
        }
        DisposeCallAndPermit(callState, requestPermit);
    }

    private static void DisposeCallAndPermit(ServerCallCancellationState? callState, ServerDispatchPermit requestPermit)
    {
        try { callState?.Dispose(); }
        finally { requestPermit.Dispose(); }
    }

    // The synchronous caller still has its service/decoder catch in scope.
    // Publish teardown faults to its observer without re-entering dispatch.
    private ValueTask ReleaseInlineDispatchResources(
        ServerCallCancellationState? callState, long requestId,
        StripedLongMap<ServerCallCancellationState> requestCancellationMap,
        ServerConnectionState connection, ServerDispatchPermit requestPermit, bool oneWay = false)
    {
        try
        {
            if (oneWay)
                ReleaseOneWayDispatchResources(callState, requestId, requestCancellationMap, connection, requestPermit);
            else
                ReleaseDispatchResources(callState, requestId, requestCancellationMap, connection, requestPermit);
            return ValueTask.CompletedTask;
        }
        catch (Exception exception)
        {
            return ValueTask.FromException(exception);
        }
    }

    private ValueTask ReleaseDispatchResourcesAfterResponseAsync(
        ValueTask responseSend,
        ServerCallCancellationState? callState,
        long requestId,
        StripedLongMap<ServerCallCancellationState> requestCancellationMap,
        ServerConnectionState connection,
        ServerDispatchPermit requestPermit)
    {
        if (requestPermit.IsReserved)
            requestPermit.ReleaseDecodeResources();

        if (responseSend.IsCompletedSuccessfully)
            return ReleaseInlineDispatchResources(callState, requestId, requestCancellationMap, connection, requestPermit);

        return AwaitResponseAndReleaseDispatchResourcesAsync(
            responseSend,
            callState,
            requestId,
            requestCancellationMap,
            connection,
            requestPermit);
    }

    private ValueTask AwaitResponseAndReleaseDispatchResourcesAsync(
        ValueTask responseSend,
        ServerCallCancellationState? callState,
        long requestId,
        StripedLongMap<ServerCallCancellationState> requestCancellationMap,
        ServerConnectionState connection,
        ServerDispatchPermit requestPermit)
        => requestPermit.HeapOwner is { } heapOwner
            ? AwaitResponseAndReleaseDispatchResourcesCoreAsync(
                responseSend, callState, requestId, requestCancellationMap,
                connection, heapOwner)
            : AwaitResponseAndReleaseDispatchResourcesCoreAsync(
                responseSend, callState, requestId, requestCancellationMap,
                connection, requestPermit);

    private async ValueTask AwaitResponseAndReleaseDispatchResourcesCoreAsync<TOwner>(
        ValueTask responseSend,
        ServerCallCancellationState? callState,
        long requestId,
        StripedLongMap<ServerCallCancellationState> requestCancellationMap,
        ServerConnectionState connection,
        TOwner requestPermit)
        where TOwner : IDispatchPermitCarrier
    {
        try
        {
            await responseSend.ConfigureAwait(false);
        }
        finally
        {
            ReleaseDispatchResources(
                callState,
                requestId,
                requestCancellationMap,
                connection,
                requestPermit.AsDispatchPermit());
        }
    }

    private ValueTask CompletePayloadResponseAndReleaseDispatchResourcesAsync(
        ValueTask responseSend,
        RpcSession session,
        ServerCallCancellationState? callState,
        long requestId,
        StripedLongMap<ServerCallCancellationState> requestCancellationMap,
        ServerConnectionState connection,
        ServerDispatchPermit requestPermit)
    {
        if (responseSend.IsCompletedSuccessfully)
            return ReleaseInlineDispatchResources(callState, requestId, requestCancellationMap, connection, requestPermit);

        return AwaitPayloadResponseAndReleaseDispatchResourcesAsync(
            responseSend,
            session,
            callState,
            requestId,
            requestCancellationMap,
            connection,
            requestPermit);
    }

    private ValueTask AwaitPayloadResponseAndReleaseDispatchResourcesAsync(
        ValueTask responseSend,
        RpcSession session,
        ServerCallCancellationState? callState,
        long requestId,
        StripedLongMap<ServerCallCancellationState> requestCancellationMap,
        ServerConnectionState connection,
        ServerDispatchPermit requestPermit)
        => requestPermit.HeapOwner is { } heapOwner
            ? AwaitPayloadResponseAndReleaseDispatchResourcesCoreAsync(
                responseSend, session, callState, requestId,
                requestCancellationMap, connection, heapOwner)
            : AwaitPayloadResponseAndReleaseDispatchResourcesCoreAsync(
                responseSend, session, callState, requestId,
                requestCancellationMap, connection, requestPermit);

    private async ValueTask AwaitPayloadResponseAndReleaseDispatchResourcesCoreAsync<TOwner>(
        ValueTask responseSend,
        RpcSession session,
        ServerCallCancellationState? callState,
        long requestId,
        StripedLongMap<ServerCallCancellationState> requestCancellationMap,
        ServerConnectionState connection,
        TOwner requestPermit)
        where TOwner : IDispatchPermitCarrier
    {
        try
        {
            try
            {
                await responseSend.ConfigureAwait(false);
            }
            catch (SharpLinkCompressionProviderException exception)
            {
                await session.SendRpcErrorWithBackpressureAsync(
                    requestId,
                    exception,
                    connection.ConnectionToken).ConfigureAwait(false);
            }
        }
        finally
        {
            ReleaseDispatchResources(
                callState,
                requestId,
                requestCancellationMap,
                connection,
                requestPermit.AsDispatchPermit());
        }
    }

    // Tracking failed after invocation started, so the ordinary read-loop await
    // keeps the binding and log scope while this cold owner joins physical work.
    private async ValueTask CompleteFailedTrackedDispatchAsync(
        Exception trackingError, ValueTask invocation, ServiceInvocationHandoff handoff,
        IRpcByteBufferWriter? writer, ServerConnectionState connection, long requestId,
        StripedLongMap<ServerCallCancellationState> requestCancellationMap, ServerDispatchPermit requestPermit,
        RpcDeadline deadline, CancellationToken serverLoopToken, SharpLinkCallContextSnapshot? callContext,
        SharpLinkMetadata? metadata, RpcMethodDescriptor method, CancellationToken invokeToken)
    {
        var scope = handoff.DeferredServiceScope;
        if (scope.Context is { } scopeContext)
            invocation = RestoreDeferredServiceScope(invocation, scope.Lease, scopeContext);
        else if (handoff.DeferredMetrics.IsEnabled)
            invocation = ObserveServerCallAsync(invocation, handoff.DeferredMetrics);

        try
        {
            var session = connection.Session;
            CompleteFailedRequestStreams(session, requestId, trackingError);
            if (TryClaimCallCompletion(null, deadline, serverLoopToken))
            {
                var responseError = trackingError is OperationCanceledException
                    ? MapServerCancellationException(null, deadline)
                    : MapServiceException(
                        trackingError, callContext ?? connection.GetCallContextSnapshot(deadline, metadata),
                        session, method, requestId, invokeToken);
                await session.SendRpcErrorWithBackpressureAsync(
                    requestId, responseError, connection.ConnectionToken).ConfigureAwait(false);
            }
        }
        finally
        {
            try { await AwaitDispatchAsync(invocation, requestId).ConfigureAwait(false); }
            finally
            {
                try
                {
                    if (writer is not null)
                        _runtimeContext.Buffers.Return(writer);
                }
                finally
                {
                    ReleaseDispatchResources(null, requestId, requestCancellationMap, connection, requestPermit);
                }
            }
        }
    }

}
