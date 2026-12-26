namespace SharpLink.Server;

internal sealed partial class SharpLinkServer
{
    private ServerCallCancellationState? CreateTrackedCallState(
        ServerConnectionState connection,
        long requestId,
        RpcDeadline deadline,
        CancellationToken serverLoopToken,
        CancellationToken moduleDrainingToken,
        bool supportsCooperativeCancellation,
        StripedLongMap<ServerCallCancellationState> requestCancellationMap,
        AdmissionLease? admissionLease = null)
    {
        if (!supportsCooperativeCancellation && !moduleDrainingToken.CanBeCanceled && admissionLease is null)
            return null;

        var callState = ServerCallCancellationState.Rent(
            requestId,
            deadline,
            _runtimeContext.TimeProvider,
            serverLoopToken,
            _forceStopCts.Token,
            moduleDrainingToken,
            supportsCooperativeCancellation);
        if (admissionLease is not null)
            callState.AttachAdmissionLease(admissionLease);
        requestCancellationMap.Set(requestId, callState);
        connection.DeadlineScheduler.Register(callState);
        return callState;
    }

    private ServerCallCancellationState EnsurePreDecodeCallState(
        ServerConnectionState connection,
        ServerCallCancellationState? callState,
        long requestId,
        RpcDeadline deadline,
        CancellationToken serverLoopToken,
        CancellationToken moduleDrainingToken,
        StripedLongMap<ServerCallCancellationState> requestCancellationMap)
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
            supportsCooperativeCancellation: true);
        requestCancellationMap.Set(requestId, callState);
        connection.DeadlineScheduler.Register(callState);
        return callState;
    }

    private ServerCallCancellationState EnsureTrackedCallState(
        ServerConnectionState connection,
        ServerCallCancellationState? callState,
        long requestId,
        RpcDeadline deadline,
        CancellationToken serverLoopToken,
        CancellationToken moduleDrainingToken,
        StripedLongMap<ServerCallCancellationState> requestCancellationMap)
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
            supportsCooperativeCancellation: false);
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

    private SharpLinkException ResolveExpiredDispatchError(ServerCallCancellationState? callState)
    {
        // A queued grant or decode can resume after another terminal already won.
        // Claim expiry at the same gate without sampling the clock a second time.
        if (callState is not null && !callState.TryCancel(ServerCallCancellationReason.DeadlineExceeded) &&
            callState.Reason != ServerCallCancellationReason.DeadlineExceeded)
            return MapServerCancellationException(callState, callState.Deadline);

        return new SharpLinkException(
            SharpLinkErrorCode.DeadlineExceeded,
            "Request deadline exceeded before dispatch.");
    }

    private SharpLinkException MapServerCancellationException(
        ServerCallCancellationState? callState,
        RpcDeadline deadline)
        => ServerCallTerminationMapper.CreateServerCancellationException(
            callState?.Reason,
            callState is null && IsDeadlineExceeded(deadline));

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
                new SharpLinkException(
                    SharpLinkErrorCode.Unavailable,
                    "RPC module is draining"),
                cancellationToken);
        }

        return ValueTask.CompletedTask;
    }

}
