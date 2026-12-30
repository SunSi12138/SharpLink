using System.Runtime.CompilerServices;

namespace SharpLink.Runtime;

internal sealed partial class RpcSession
{
    // A trailing flush receipt never consumes a gather slot. A nonnegative
    // tail index leaves the last wire frame in its original owner.
    internal static int SocketBatchCopyLength(ReadOnlySpan<OwnedFrame> batch, bool plainTcp, out int tailIndex)
    {
        const int limit = 16 * 1024;
        tailIndex = -1;
        if (!batch.IsEmpty && batch[^1].Length == 0)
            batch = batch[..^1];
        if (batch.Length < 2)
            return 0;

        var length = 0;
        for (var i = 0; i < batch.Length; i++)
        {
            var bytes = batch[i].Length;
            if (bytes <= 0)
                return 0;
            if (bytes > limit - length)
            {
                if (!plainTcp || batch.Length <= SocketTransportConnection.MaxGatherSegments ||
                    i != batch.Length - 1 || bytes > 2 * limit - length)
                    return 0;

                // Preserve the existing direct-send behavior of custom memory
                // managers, including their cancellation and access failures.
                foreach (ref readonly var frame in batch)
                {
                    if (frame.Memory.Length != frame.Length ||
                        MemoryMarshal.TryGetMemoryManager<byte, MemoryManager<byte>>(frame.Memory, out _))
                        return 0;
                }
                tailIndex = i;
                return length;
            }
            length += bytes;
        }
        return length;
    }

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
                if (_vectoredTransport is SocketTransportConnection socket)
                {
                    // No gather descriptors or additional async frame are needed
                    // when the only owner spans the whole socket submission.
                    if (pending.Count == 1)
                    {
                        var frame = pending[0];
                        if (frame.Length == 0)
                            return ValueTask.FromResult(new FlushResult(isCanceled: false, isCompleted: false));
                        SharpLinkTelemetry.RecordSentBytes(frame.Length);
                        return socket.WriteFrameAsync(frame.Memory, _sessionCancellation);
                    }
                    var length = SocketBatchCopyLength(CollectionsMarshal.AsSpan(pending), socket.IsPlainTcp, out var tail);
                    if (tail >= 0)
                        return WriteSocketPrefixAsync(pending, length, tail);
                    if (length != 0)
                    {
                        CopyPendingBatch(pending, length);
                        SharpLinkTelemetry.RecordSentBytes(length);
                        return _output.FlushAsync(_sessionCancellation);
                    }
                }
                return WriteVectoredBatchAsync(pending);
            }

            WritePendingBatch(pending);
            return _output.FlushAsync(_sessionCancellation);
        }

        // Crossing the copy limit with the last frame can turn one flush into
        // many native gathers. Keep a single direct socket operation and hold
        // the scratch bytes through all partial sends, including cancellation.
        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        private async ValueTask<FlushResult> WriteSocketPrefixAsync(List<OwnedFrame> pending, int length, int tail)
        {
            var segments = _vectoredSegments ??= new ReadOnlyMemory<byte>[2];
            var prefix = ArrayPool<byte>.Shared.Rent(length);
            try
            {
                var offset = 0;
                for (var i = 0; i < tail; i++)
                {
                    var frame = pending[i];
                    frame.Memory.Span.CopyTo(prefix.AsSpan(offset));
                    offset += frame.Length;
                }
                segments[0] = prefix.AsMemory(0, length);
                segments[1] = pending[tail].Memory;
                SharpLinkTelemetry.RecordSentBytes(length + segments[1].Length);
                return await _vectoredTransport!.WriteVectoredAsync(
                    segments.AsMemory(0, 2), _sessionCancellation).ConfigureAwait(false);
            }
            finally
            {
                segments.AsSpan(0, 2).Clear();
                ArrayPool<byte>.Shared.Return(prefix);
            }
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
                var nextSize = Math.Max(2, (int)BitOperations.RoundUpToPowerOf2((uint)count));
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
