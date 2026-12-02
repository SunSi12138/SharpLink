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
        _ = connection;
        if (requestPermit.IsReserved)
            requestPermit.ReleaseDecodeResources();
        if (callState is not null)
        {
            if (requestPermit.IsActive)
                requestPermit.TransferDecodedBytesTo(callState);
            requestCancellationMap.TryRemove(requestId, callState);
            callState.Dispose();
        }
        requestPermit.Dispose();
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
        {
            ReleaseDispatchResources(
                callState,
                requestId,
                requestCancellationMap,
                connection,
                requestPermit);
            return ValueTask.CompletedTask;
        }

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
        {
            ReleaseDispatchResources(
                callState,
                requestId,
                requestCancellationMap,
                connection,
                requestPermit);
            return ValueTask.CompletedTask;
        }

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

}
