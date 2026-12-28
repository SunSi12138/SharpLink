using System.Globalization;
using SharpLink.Sdk;

namespace SharpLink.UnitTests.Protocol;

// Pipe-based test model. Production peer traffic uses RpcSession and ReversePeerTransport.
internal sealed partial class SymmetricPeerSession
{
    internal readonly record struct Reply(ReadOnlyMemory<byte> Body, SharpLinkMetadata? Metadata = null);

    private sealed class Pending(int depth)
    {
        public int Depth { get; } = depth;
        public long ResponseBytes;
        public readonly CancellationTokenSource Stop = new();
        public readonly TaskCompletionSource<(Reply Reply, Exception? Failure)> Completion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Fail(Exception error)
        {
            if (Completion.TrySetResult((default, error)))
                Stop.Cancel();
        }
    }

    private readonly Dictionary<ulong, Pending> _pending = [];
    private long _outboundBytes;
    private long _receivedResponseBytes;
    private const string ParentKey = "sharplink-peer-parent-id";

    public async ValueTask<ReadOnlyMemory<byte>> InvokeRawAsync(RpcRouteId routeId, ReadOnlyMemory<byte> requestPayload,
        RpcFramePriority priority = RpcFramePriority.Request, CancellationToken cancellationToken = default)
        => (await InvokeWithMetadataAsync(routeId, requestPayload, priority: priority,
            cancellationToken: cancellationToken).ConfigureAwait(false)).Body;

    internal ValueTask<Reply> InvokeWithMetadataAsync(RpcRouteId routeId, ReadOnlyMemory<byte> requestPayload,
        SharpLinkMetadata? metadata = null, TimeSpan? timeBudget = null,
        RpcFramePriority priority = RpcFramePriority.Request, CancellationToken cancellationToken = default)
        => InvokeCoreAsync(routeId, requestPayload, metadata, timeBudget, priority, false, cancellationToken);

    internal async ValueTask SendOneWayAsync(RpcRouteId routeId, ReadOnlyMemory<byte> requestPayload,
        CancellationToken cancellationToken = default)
        => _ = await InvokeCoreAsync(routeId, requestPayload, null, null, RpcFramePriority.Request,
            true, cancellationToken).ConfigureAwait(false);

    private async ValueTask<Reply> InvokeCoreAsync(RpcRouteId routeId, ReadOnlyMemory<byte> body,
        SharpLinkMetadata? metadata, TimeSpan? budget, RpcFramePriority priority, bool oneWay,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!routeId.IsValid)
            throw new ArgumentOutOfRangeException(nameof(routeId));
        if (priority is not (RpcFramePriority.Request or RpcFramePriority.BulkStream))
            throw new ArgumentOutOfRangeException(nameof(priority), "Request traffic cannot consume response headroom.");
        var parent = _current.Value;
        var depth = parent is null || parent.OneWay ? 0 : parent.Depth + 1;
        if (depth > _maxDepth)
            throw Exhausted("Maximum peer callback depth exceeded.");
        if (parent?.Remaining is { } remaining && (!budget.HasValue || remaining < budget))
            budget = remaining;
        if (budget is { } delay)
        {
            if (delay <= TimeSpan.Zero)
                throw new SharpLinkException(SharpLinkErrorCode.DeadlineExceeded, "Peer call deadline expired.");
            if (delay > SharpLinkTimer.MaximumDelay)
                throw new ArgumentOutOfRangeException(nameof(budget));
        }

        metadata = WithParent(metadata, depth == 0 ? null : parent!.Id);
        var metadataBytes = metadata is null ? 0 : ProtocolV2PayloadCodec.GetMetadataPayloadLength(metadata);
        var length = (long)body.Length + ProtocolV3Constants.RequestPrefixBytes + (budget.HasValue ? 8 : 0)
            + (metadataBytes == 0 ? 0L : 4L + metadataBytes);
        if (length > _limits.MaxFramePayloadBytes || metadataBytes > _limits.MaxMetadataBytes)
            throw Exhausted("Peer request exceeds the negotiated payload limits.");

        ulong id;
        Pending pending;
        lock (_gate)
        {
            RequireActiveLocked();
            if (_pending.Count >= _limits.MaxPendingRequestsPerConnection || _outboundBytes + length > _bufferBudget)
                throw Exhausted("Peer pending call budget exceeded.");
            id = AllocateOutboundRequestId();
            pending = new Pending(depth);
            _pending.Add(id, pending);
            _outboundBytes += length;
        }

        var attempted = false;
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken,
                parent?.Token ?? default, pending.Stop.Token);
            if (budget.HasValue)
                linked.CancelAfter(budget.Value);
            var writer = new ArrayBufferWriter<byte>(checked((int)length + ProtocolV3Constants.HeaderBytes));
            var flags = oneWay ? ProtocolV2FrameFlags.OneWay :
                ProtocolV2FrameFlags.HasReturn | ProtocolV2FrameFlags.Cancellable;
            ProtocolV3FrameWriter.WriteRequestFrame(writer, id, routeId, body.Span, flags, priority, budget?.Ticks,
                metadata, _limits.MaxMetadataBytes);
            attempted = true;
            await _sendScheduler.EnqueueAsync(writer.WrittenSpan.ToArray(), priority, linked.Token).ConfigureAwait(false);
            if (oneWay)
                return default;
            var result = await pending.Completion.Task.WaitAsync(linked.Token).ConfigureAwait(false);
            if (result.Failure is not null)
                throw result.Failure;
            return result.Reply;
        }
        catch (OperationCanceledException)
        {
            if (pending.Completion.Task.IsCompletedSuccessfully)
            {
                var result = await pending.Completion.Task.ConfigureAwait(false);
                if (result.Failure is not null)
                    throw result.Failure;
                return result.Reply;
            }
            var expired = budget.HasValue && !cancellationToken.IsCancellationRequested &&
                parent?.Token.IsCancellationRequested != true;
            if (attempted && !oneWay)
                PostCancel(id, expired ? ProtocolV2CancelReason.DeadlineExceeded : ProtocolV2CancelReason.UserCancellation);
            if (expired)
                throw new SharpLinkException(SharpLinkErrorCode.DeadlineExceeded, "Peer call deadline expired.");
            cancellationToken.ThrowIfCancellationRequested();
            throw;
        }
        finally
        {
            lock (_gate)
            {
                _pending.Remove(id);
                _outboundBytes -= length;
                _receivedResponseBytes -= pending.ResponseBytes;
                PulseLocked();
            }
            pending.Stop.Dispose();
        }
    }

    private static SharpLinkMetadata? WithParent(SharpLinkMetadata? metadata, ulong? parent)
    {
        var count = metadata?.Count ?? 0;
        for (var i = 0; i < count; i++)
            if (metadata![i].Key == ParentKey)
                throw new ArgumentException("Reserved peer metadata key.", nameof(metadata));
        if (!parent.HasValue)
            return metadata;
        var entries = new KeyValuePair<string, string>[count + 1];
        entries[0] = new(ParentKey, parent.Value.ToString(CultureInfo.InvariantCulture));
        for (var i = 0; i < count; i++)
            entries[i + 1] = metadata![i];
        return new SharpLinkMetadata(entries);
    }

    private static ulong? ExtractParent(ref SharpLinkMetadata? metadata)
    {
        if (metadata is not { Count: > 0 } || metadata[0].Key != ParentKey)
            return null;
        if (!ulong.TryParse(metadata[0].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var parent) ||
            parent == 0)
            throw Invalid("Invalid peer callback parent.");
        var entries = new KeyValuePair<string, string>[metadata.Count - 1];
        for (var i = 0; i < entries.Length; i++)
            entries[i] = metadata[i + 1];
        metadata = entries.Length == 0 ? null : new SharpLinkMetadata(entries);
        return parent;
    }

    private SharpLinkException ReadError(ProtocolV2FrameFlags flags, ReadOnlySequence<byte> payload)
    {
        var error = ProtocolV2PayloadCodec.ReadError(payload, flags, _limits.MaxErrorMessageBytes);
        return new SharpLinkException(error.Code, error.DetailCode, error.Message);
    }

    private void HandleResponse(ProtocolV3FrameHeader header, ReadOnlySequence<byte> payload)
    {
        if (!IsLocalId(header.RequestId))
            throw Invalid("Peer response has the wrong request parity.");
        ValidateResultFlags(header.Flags, ProtocolV2FrameFlags.HasReturn);
        var size = payload.Length;
        var metadata = ProtocolV3FrameParser.ReadOptionalMetadata(ref payload, header.Flags, _limits.MaxMetadataBytes);
        var error = (header.Flags & ProtocolV2FrameFlags.Error) != 0 ? ReadError(header.Flags, payload) : null;
        lock (_gate)
        {
            if (!_pending.TryGetValue(header.RequestId, out var pending) || pending.Completion.Task.IsCompleted)
                return; // Late response following local cancellation.
            if (_receivedResponseBytes + size > _bufferBudget)
            {
                var capacity = Exhausted("Peer response receive budget exceeded.");
                pending.Fail(capacity);
                CancelStreamsLocked(header.RequestId, capacity);
                return;
            }
            pending.ResponseBytes = size;
            _receivedResponseBytes += size;
            if (error is null)
                pending.Completion.TrySetResult((new Reply(payload.ToArray(), metadata), null));
            else
            {
                pending.Completion.TrySetResult((default, error));
                CancelStreamsLocked(header.RequestId, error);
            }
        }
    }

    private static void ValidateResultFlags(ProtocolV2FrameFlags flags, ProtocolV2FrameFlags successFlags)
    {
        var allowed = ProtocolV2FrameFlags.HasMetadata | ((flags & ProtocolV2FrameFlags.Error) != 0
            ? ProtocolV2FrameFlags.Error | ProtocolV2FrameFlags.Truncated : successFlags);
        if ((flags & ~allowed) != 0)
            throw Invalid("Unexpected flags on a peer response or stream completion.");
    }

    private void PostCancel(ulong id, ProtocolV2CancelReason reason)
    {
        lock (_gate)
        {
            if (_fault is not null)
                return;
            var failure = new SharpLinkException(reason == ProtocolV2CancelReason.DeadlineExceeded
                ? SharpLinkErrorCode.DeadlineExceeded : SharpLinkErrorCode.Cancelled, "Peer call cancelled locally.");
            CancelStreamsLocked(id, failure);
            if (_inbound.TryGetValue(id, out var call))
                call.Cancel(reason);
            if (_pending.TryGetValue(id, out var pending))
                pending.Fail(failure);
        }

        var writer = new ArrayBufferWriter<byte>();
        ProtocolV3FrameWriter.WriteHeader(writer, ProtocolV2FrameType.Cancel, ProtocolV2FrameFlags.None,
            RpcFramePriority.Control, 1, id);
        ProtocolV2PayloadCodec.WriteCancelReason(writer, reason);
        try { _sendScheduler.Post(writer.WrittenSpan.ToArray(), RpcFramePriority.Control); }
        catch (Exception error) { FaultSession(error); }
    }

    private void HandleCancel(ulong id, ReadOnlySequence<byte> payload)
    {
        var reason = payload.IsEmpty ? ProtocolV2CancelReason.Unspecified :
            ProtocolV2PayloadCodec.ReadCancelReason(payload);
        lock (_gate)
        {
            if (_inbound.TryGetValue(id, out var call))
                call.Cancel(reason);
            var error = new SharpLinkException(reason == ProtocolV2CancelReason.DeadlineExceeded
                ? SharpLinkErrorCode.DeadlineExceeded : SharpLinkErrorCode.Cancelled, "Peer cancelled the call.");
            if (_pending.TryGetValue(id, out var pending))
                pending.Fail(error);
            CancelStreamsLocked(id, error);
        }
    }
}
