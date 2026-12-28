using System.Runtime.CompilerServices;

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
            or ProtocolV2FrameType.HealthResponse => RpcFramePriority.Control,
        ProtocolV2FrameType.Response => RpcFramePriority.UnaryResponse,
        ProtocolV2FrameType.Request => RpcFramePriority.Request,
        ProtocolV2FrameType.StreamData
            or ProtocolV2FrameType.StreamComplete => RpcFramePriority.BulkStream,
        _ => RpcFramePriority.Request
    };
}

internal sealed partial class RpcSession
{
    private sealed partial class SendPump
    {
        private readonly IVectoredWriteTransport? _vectoredTransport;
        private ReadOnlyMemory<byte>[]? _vectoredSegments;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private ValueTask<FlushResult> WriteAndFlushPendingBatch(List<OwnedFrame> pending)
        {
            if (_vectoredTransport is not null)
                return WriteVectoredBatchAsync(_vectoredTransport, pending);

            WritePendingBatch(pending);
            return _output.FlushAsync(_sessionCancellation);
        }

        private ValueTask<FlushResult> WriteVectoredBatchAsync(
            IVectoredWriteTransport vectored,
            List<OwnedFrame> pending)
        {
            var count = pending.Count;
            var segments = _vectoredSegments;
            if (segments is null || segments.Length < count)
            {
                var nextSize = Math.Max(16, count);
                segments = new ReadOnlyMemory<byte>[nextSize];
                _vectoredSegments = segments;
            }

            var writtenCount = 0;
            var totalBytes = 0;
            for (var index = 0; index < count; index++)
            {
                var frame = pending[index];
                if (frame.Length == 0)
                    continue;
                segments[writtenCount++] = frame.Memory;
                totalBytes = checked(totalBytes + frame.Length);
            }

            if (writtenCount == 0)
                return ValueTask.FromResult(new FlushResult(isCanceled: false, isCompleted: false));

            SharpLinkTelemetry.RecordSentBytes(totalBytes);
            return vectored.WriteVectoredAsync(
                segments.AsMemory(0, writtenCount),
                _sessionCancellation);
        }
    }
}
