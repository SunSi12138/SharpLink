namespace SharpLink.Runtime;

/// <summary>
/// Classifies frames into Protocol v3 priority lanes while preserving the Exp 2
/// same-lane FIFO invariant: <see cref="ProtocolV2FrameType.StreamComplete"/> MUST travel
/// in the same <see cref="RpcFramePriority.BulkStream"/> lane as its stream's
/// <see cref="ProtocolV2FrameType.StreamData"/> frames so terminal EOF never overtakes payload.
/// </summary>
internal static class RpcFramePriorityClassifier
{
    public static RpcFramePriority Classify(ProtocolV2FrameType frameType) => frameType switch
    {
        ProtocolV2FrameType.HandshakeRequest
            or ProtocolV2FrameType.HandshakeResponse
            or ProtocolV2FrameType.Ping
            or ProtocolV2FrameType.Pong
            or ProtocolV2FrameType.Cancel
            or ProtocolV2FrameType.WindowUpdate
            or ProtocolV2FrameType.GoAway
            or ProtocolV2FrameType.HealthCheck
            or ProtocolV2FrameType.SessionRefreshRequested
            or ProtocolV2FrameType.HealthResponse => RpcFramePriority.Control,
        ProtocolV2FrameType.Response => RpcFramePriority.UnaryResponse,
        ProtocolV2FrameType.Request => RpcFramePriority.Request,
        ProtocolV2FrameType.StreamData
            or ProtocolV2FrameType.StreamComplete => RpcFramePriority.BulkStream,
        _ => RpcFramePriority.Request
    };
}
