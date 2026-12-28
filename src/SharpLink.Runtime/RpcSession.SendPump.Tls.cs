namespace SharpLink.Runtime;

internal sealed partial class RpcSession
{
    private sealed partial class SendPump
    {
        private const int SmallTlsBatchBytes = 256;
        private readonly bool _collectTlsTail;

        // A publisher can finish between the empty normal FIFO read and the end
        // of the copy. Only extend an ordinary drain in the span already lent by
        // the TLS writer. Neither a second segment nor a wait is worthwhile here.
        private int CopyReadyTlsTail(List<OwnedFrame> pending, Span<byte> destination, int offset)
        {
            // Inspect the copied bytes, never a custom writer a second time.
            var start = 0;
            for (var i = 0; i < pending.Count; i++)
            {
                if (!IsRpcData(destination.Slice(start, pending[i].Length)))
                    return offset;
                start += pending[i].Length;
            }

            const int maxExtraFrames = 4;
            for (var i = 0; i < maxExtraFrames && pending.Count < pending.Capacity; i++)
            {
                // Only the pump removes frames. A pooled head has immutable
                // array-backed memory, so inspecting it cannot invoke user code.
                if (!_normalQueue.Reader.TryPeek(out var head) ||
                    head.ForceFlush || head.RequiresWindowUpdates ||
                    head.Owner is not PooledByteBufferWriter ||
                    head.Length > SmallTlsBatchBytes || head.Length > destination.Length - offset ||
                    !IsRpcData(head.Memory.Span))
                    break;

                var policy = _flushPolicyState.Capture();
                if (policy.ExplicitBatchWindowEnabled || policy.FlushEveryFrame ||
                    head.Length > policy.FlushSizeThreshold - offset ||
                    IsStopRequested || _sessionCancellation.IsCancellationRequested ||
                    !_session.CanAcceptCalls || HasProgressFrames() ||
                    !_normalQueue.Reader.TryRead(out var frame))
                    break;

                // The terminal drain must own this reservation even on failure.
                pending.Add(frame);
                frame.Memory.Span.CopyTo(destination[offset..]);
                offset += frame.Length;
            }
            return offset;

            static bool IsRpcData(ReadOnlySpan<byte> bytes)
                => bytes.Length >= ProtocolV2Constants.HeaderBytes &&
                    (ProtocolV2FrameType)bytes[5] is ProtocolV2FrameType.Request or ProtocolV2FrameType.Response;
        }
    }
}
