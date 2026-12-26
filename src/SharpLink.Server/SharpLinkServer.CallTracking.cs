namespace SharpLink.Server;

internal sealed partial class SharpLinkServer
{
    private ServerCallCancellationState? CreateActiveCallStateIfNeeded(
        ServerConnectionState connection,
        long requestId,
        RpcDeadline deadline,
        CancellationToken serverLoopToken,
        CancellationToken moduleDrainingToken,
        bool supportsCooperativeCancellation,
        StripedLongMap<ServerCallCancellationState> requestCancellationMap,
        ServerDispatchPermit requestOwner,
        bool trackStreams = false)
    {
        if (!supportsCooperativeCancellation && !moduleDrainingToken.CanBeCanceled && !trackStreams)
            return null;

        // Only direct dispatch reaches this point with an active permit and no
        // tracked state. Decode and admission have their own rollback boundaries.
        try
        {
            return EnsureTrackedCallState(
                connection, null, requestId, deadline, serverLoopToken, moduleDrainingToken,
                requestCancellationMap, supportsCooperativeCancellation);
        }
        catch
        {
            try { requestOwner.Dispose(); }
            catch (Exception) { }
            throw;
        }
    }

    private ServerCallCancellationState EnsurePreDecodeCallState(
        ServerConnectionState connection,
        ServerCallCancellationState? callState,
        long requestId,
        RpcDeadline deadline,
        CancellationToken serverLoopToken,
        CancellationToken moduleDrainingToken,
        StripedLongMap<ServerCallCancellationState> requestCancellationMap)
        => EnsureTrackedCallState(
            connection, callState, requestId, deadline, serverLoopToken, moduleDrainingToken,
            requestCancellationMap, supportsCooperativeCancellation: true);

    private ServerCallCancellationState EnsureTrackedCallState(
        ServerConnectionState connection,
        ServerCallCancellationState? callState,
        long requestId,
        RpcDeadline deadline,
        CancellationToken serverLoopToken,
        CancellationToken moduleDrainingToken,
        StripedLongMap<ServerCallCancellationState> requestCancellationMap,
        bool supportsCooperativeCancellation = false)
    {
        if (callState is not null)
            return callState;

        callState = ServerCallCancellationState.Rent(
            requestId,
            deadline,
            _runtimeContext.TimeProvider,
            serverLoopToken,
            _forceStopCts.Token,
            moduleDrainingToken,
            supportsCooperativeCancellation);
        try
        {
            requestCancellationMap.Set(requestId, callState);
            connection.DeadlineScheduler.Register(callState);
            return callState;
        }
        catch
        {
            // Set may already have published this owner. Remove only this lease
            // and keep the original tracking failure even if cleanup fails.
            try
            {
                try { requestCancellationMap.TryRemove(requestId, callState); }
                finally { callState.Dispose(); }
            }
            catch (Exception) { }
            throw;
        }
    }

    private bool TryClaimCallCompletion(ServerCallCancellationState callState)
    {
        if (callState.TryClaimResponse())
            return true;
        if (callState.TryRecordAbandoned())
        {
            SharpLinkTelemetry.RecordAbandonedCall(
                "server",
                ServerCallTerminationMapper.GetTerminationReasonTag(callState.Reason));
            LogRpcCallAbandoned(_logger, callState.Reason);
        }
        return false;
    }

    private bool TryClaimCallCompletion(
        ServerCallCancellationState? callState,
        RpcDeadline deadline,
        CancellationToken serverLoopToken)
    {
        if (callState is not null)
            return TryClaimCallCompletion(callState);

        var reason = IsDeadlineExceeded(deadline)
            ? ServerCallCancellationReason.DeadlineExceeded
            : serverLoopToken.IsCancellationRequested
                ? ServerCallCancellationReason.ConnectionClosed
                : ServerCallCancellationReason.None;
        if (reason == ServerCallCancellationReason.None)
            return true;

        SharpLinkTelemetry.RecordAbandonedCall(
            "server",
            ServerCallTerminationMapper.GetTerminationReasonTag(reason));
        LogRpcCallAbandoned(_logger, reason);
        return false;
    }

    private static (SharpLinkErrorCode Code, ushort DetailCode, string Message) ResolveExpiredDispatchError(
        ServerCallCancellationState? callState)
    {
        // A queued grant or decode can resume after another terminal already won.
        // Claim expiry at the same gate without sampling the clock a second time.
        if (callState is not null && !callState.TryCancel(ServerCallCancellationReason.DeadlineExceeded) &&
            callState.Reason != ServerCallCancellationReason.DeadlineExceeded)
            return ServerCallTerminationMapper.GetServerCancellationError(callState.Reason, deadlineExceeded: false);

        return (SharpLinkErrorCode.DeadlineExceeded, SharpLinkErrorDetails.Unspecified,
            "Request deadline exceeded before dispatch.");
    }

    private SharpLinkException MapServerCancellationException(
        ServerCallCancellationState? callState,
        RpcDeadline deadline)
        => ServerCallTerminationMapper.CreateServerCancellationException(
            callState?.Reason,
            callState is null && IsDeadlineExceeded(deadline));

    private ValueTask SendServerCancellationAsync(
        RpcSession session,
        long requestId,
        ServerCallCancellationState? callState,
        RpcDeadline deadline,
        CancellationToken cancellationToken)
    {
        var error = ServerCallTerminationMapper.GetServerCancellationError(
            callState?.Reason,
            callState is null && IsDeadlineExceeded(deadline));
        return session.SendRpcErrorWithBackpressureAsync(
            requestId, error.Code, error.DetailCode, error.Message, cancellationToken);
    }

    private static ValueTask TrySendModuleDrainError(
        ServerCallCancellationState? callState,
        RpcSession session,
        long requestId,
        CancellationToken cancellationToken)
    {
        if (callState?.TryClaimModuleDrainResponse() == true)
        {
            return session.SendRpcErrorWithBackpressureAsync(
                requestId,
                SharpLinkErrorCode.Unavailable,
                SharpLinkErrorDetails.Unspecified,
                "RPC module is draining",
                cancellationToken);
        }

        return ValueTask.CompletedTask;
    }

}
