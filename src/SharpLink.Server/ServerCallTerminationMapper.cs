namespace SharpLink.Server;

internal static class ServerCallTerminationMapper
{
    internal static ServerCallCancellationReason MapRemoteCancellationReason(
        ProtocolV2CancelReason reason)
        => reason switch
        {
            ProtocolV2CancelReason.DeadlineExceeded => ServerCallCancellationReason.DeadlineExceeded,
            ProtocolV2CancelReason.ConsumerAbandoned => ServerCallCancellationReason.ConsumerAbandoned,
            ProtocolV2CancelReason.Unspecified or
            ProtocolV2CancelReason.UserCancellation => ServerCallCancellationReason.RemoteCancel,
            _ => throw new ArgumentOutOfRangeException(nameof(reason), reason, null)
        };

    internal static string GetTerminationReasonTag(ServerCallCancellationReason reason)
        => reason switch
        {
            ServerCallCancellationReason.RemoteCancel => "remote_cancel",
            ServerCallCancellationReason.ConsumerAbandoned => "consumer_abandoned",
            ServerCallCancellationReason.DeadlineExceeded => "deadline_exceeded",
            ServerCallCancellationReason.ModuleDraining => "module_draining",
            ServerCallCancellationReason.ServerStopping => "server_stopping",
            ServerCallCancellationReason.ConnectionClosed => "connection_closed",
            ServerCallCancellationReason.AdmissionResourceExhausted => "admission_resource_exhausted",
            ServerCallCancellationReason.PreAdmissionStreamResourceExhausted =>
                "pre_admission_stream_resource_exhausted",
            _ => "unknown"
        };

    internal static SharpLinkException CreateServerCancellationException(
        ServerCallCancellationReason? reason,
        bool deadlineExceeded)
    {
        var error = GetServerCancellationError(reason, deadlineExceeded);
        return new SharpLinkException(error.Code, error.DetailCode, error.Message);
    }

    // Only local consumers (streams, interceptors) need an exception instance.
    internal static (SharpLinkErrorCode Code, ushort DetailCode, string Message) GetServerCancellationError(
        ServerCallCancellationReason? reason,
        bool deadlineExceeded)
        => (reason ?? (deadlineExceeded
            ? ServerCallCancellationReason.DeadlineExceeded
            : ServerCallCancellationReason.RemoteCancel)) switch
        {
            ServerCallCancellationReason.DeadlineExceeded => (
                SharpLinkErrorCode.DeadlineExceeded, SharpLinkErrorDetails.Unspecified,
                "Request deadline exceeded."),
            ServerCallCancellationReason.ServerStopping => (
                SharpLinkErrorCode.Unavailable, SharpLinkErrorDetails.Unspecified,
                "Server is stopping."),
            ServerCallCancellationReason.ModuleDraining => (
                SharpLinkErrorCode.Unavailable, SharpLinkErrorDetails.Unspecified,
                "RPC module is draining"),
            ServerCallCancellationReason.ConnectionClosed => (
                SharpLinkErrorCode.ConnectionClosed, SharpLinkErrorDetails.Unspecified,
                "Connection closed."),
            ServerCallCancellationReason.AdmissionResourceExhausted => (
                SharpLinkErrorCode.ResourceExhausted, SharpLinkErrorDetails.Unspecified,
                "Admission queue retained-byte capacity was exhausted."),
            ServerCallCancellationReason.PreAdmissionStreamResourceExhausted => (
                SharpLinkErrorCode.ResourceExhausted,
                SharpLinkResourceExhaustion.GetDetailCode(SharpLinkResourceExhaustion.ServerPreAdmissionStreamBytes),
                "Pre-admission stream retained-byte capacity was exhausted " +
                $"({SharpLinkResourceExhaustion.ServerPreAdmissionStreamBytes})."),
            _ => (SharpLinkErrorCode.Cancelled, SharpLinkErrorDetails.Unspecified, "Request canceled.")
        };
}
