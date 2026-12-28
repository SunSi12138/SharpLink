using System.Runtime.CompilerServices;

namespace SharpLink.Runtime;

internal sealed partial class RpcSession
{
    private sealed partial class SendPump
    {
        private readonly bool _useTransportLanes;
        private readonly IVectoredWriteTransport? _vectoredTransport;
        private ReadOnlyMemory<byte>[]? _vectoredSegments;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private ValueTask<FlushResult> WriteAndFlushPendingBatch(List<OwnedFrame> pending)
        {
            if (_useTransportLanes)
                return WriteLaneBatch(pending);
            if (_vectoredTransport is not null)
            {
                if (pending.Count > 1 && _vectoredTransport is SocketTransportConnection &&
                    TryCopySmallSocketBatch(pending))
                    return _output.FlushAsync(_sessionCancellation);
                return WriteVectoredBatchAsync(pending);
            }

            WritePendingBatch(pending);
            return _output.FlushAsync(_sessionCancellation);
        }

        // One contiguous write avoids pinning many tiny buffers and splitting a
        // single flush into several native scatter/gather calls. Never delay a send
        // to fill the batch. Keep single frames and large payloads on the direct path.
        private bool TryCopySmallSocketBatch(List<OwnedFrame> pending)
        {
            const int maxCopyBytes = 16 * 1024;
            var count = pending.Count - (pending[^1].Length == 0 ? 1 : 0);
            if (count < 2)
                return false;

            var length = 0;
            for (var i = 0; i < count; i++)
            {
                var bytes = pending[i].Length;
                if (bytes > maxCopyBytes - length)
                    return false;
                length += bytes;
            }

            CopyPendingBatch(pending, length);
            SharpLinkTelemetry.RecordSentBytes(length);
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool StartsNewLane(List<OwnedFrame> pending, in OwnedFrame next)
            => _useTransportLanes && pending.Count != 0 && next.Length != 0 &&
               pending[0].Priority != next.Priority;

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
        private async ValueTask SwitchLaneAsync(List<OwnedFrame> pending, OwnedFrame next)
        {
            // End a contiguous run before adding the next frame. Never gather
            // non-adjacent runs by priority or submit two physical runs in parallel.
            try
            {
                await FlushAndReleaseAsync(pending).ConfigureAwait(false);
            }
            finally
            {
                // Even if writing or returning the old owners failed, terminal
                // drain now owns this already-dequeued frame and its byte charge.
                pending.Add(next);
            }
        }

        private ValueTask<FlushResult> WriteLaneBatch(List<OwnedFrame> pending)
        {
            // A zero-byte flush marker always ends its batch. It takes a
            // receipt on the preceding run but must never go onto the wire.
            var count = pending.Count - (pending[^1].Length == 0 ? 1 : 0);
            if (count == 0)
                return ValueTask.FromResult(new FlushResult(isCanceled: false, isCompleted: false));
            if (count != 1)
                return WriteVectoredBatchAsync(pending);

            var frame = pending[0];
            SharpLinkTelemetry.RecordSentBytes(frame.Length);
            return ((IMultiLaneTransport)_session._transport).WriteLaneAsync(
                frame.Priority, frame.Memory, _sessionCancellation);
        }

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        private async ValueTask<FlushResult> WriteVectoredBatchAsync(List<OwnedFrame> pending)
        {
            var count = pending.Count;
            if (count == 1 && pending[0].Length == 0)
                return new FlushResult(isCanceled: false, isCompleted: false);

            // Keep only a bounded descriptor cache per connection. A large
            // transient burst can borrow descriptors without retaining its peak.
            const int maxCachedSegments = 256;
            var borrowed = count > maxCachedSegments;
            var segments = borrowed
                ? ArrayPool<ReadOnlyMemory<byte>>.Shared.Rent(count)
                : _vectoredSegments;
            if (segments is null || segments.Length < count)
            {
                var nextSize = Math.Max(16, (int)BitOperations.RoundUpToPowerOf2((uint)count));
                segments = _vectoredSegments = new ReadOnlyMemory<byte>[nextSize];
            }

            var writtenCount = 0;
            try
            {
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
                    return new FlushResult(isCanceled: false, isCompleted: false);
                // A reverse session forwards each segment through the physical pump.
                // Only that pump submits it to the wire and owns its byte count.
                if (_vectoredTransport is not ReversePeerTransport)
                    SharpLinkTelemetry.RecordSentBytes(totalBytes);
                var batch = segments.AsMemory(0, writtenCount);
                var write = _useTransportLanes
                    ? ((IMultiLaneTransport)_session._transport).WriteLaneVectoredAsync(
                        pending[0].Priority, batch, _sessionCancellation)
                    : _vectoredTransport!.WriteVectoredAsync(batch, _sessionCancellation);
                return await write.ConfigureAwait(false);
            }
            finally
            {
                // The transport can still read every segment until its await
                // completes. Drop references on success, cancellation and fault.
                if (borrowed)
                    ArrayPool<ReadOnlyMemory<byte>>.Shared.Return(segments, clearArray: true);
                else
                    segments.AsSpan(0, writtenCount).Clear();
            }
        }
    }
}
