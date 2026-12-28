using System.Buffers.Binary;
using System.Diagnostics;
using SharpLink.Sdk;

namespace SharpLink.UnitTests.Protocol;

// Pipe-based test model. Production peer traffic uses RpcSession and ReversePeerTransport.
internal sealed partial class SymmetricPeerSession
{
    internal delegate ValueTask<Reply> MetadataHandler(PeerInboundCallContext context, SharpLinkMetadata? metadata);

    private readonly RpcRouteTable<MetadataHandler>? _inboundRoutes;
    private readonly SemaphoreSlim[]? _slots;
    private readonly int _inboundLimit;
    private readonly int _maxDepth;
    private readonly Dictionary<ulong, Inbound> _inbound = [];
    private readonly AsyncLocal<Inbound?> _current = new();
    private long _inboundBytes;
    private long _sendingResponseBytes;

    private sealed class Inbound
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly long _started = Stopwatch.GetTimestamp();
        private readonly TimeSpan? _budget;
        private Task? _cancellation;
        private volatile bool _cancelled;

        internal Inbound(ulong id, int depth, bool oneWay, TimeSpan? budget)
        {
            Id = id;
            Depth = depth;
            OneWay = oneWay;
            _budget = budget;
            Token = _stop.Token;
            if (budget.HasValue)
                _stop.CancelAfter(budget.Value);
        }

        internal ulong Id { get; }
        internal int Depth { get; }
        internal bool OneWay { get; }
        internal CancellationToken Token { get; }
        internal TimeSpan? Remaining => _budget - Stopwatch.GetElapsedTime(_started);
        internal bool Cancelled => _cancelled;

        // User cancellation registrations never run inside the frame parser or the session lock.
        internal void Cancel(ProtocolV2CancelReason reason)
        {
            _cancelled = true;
            _cancellation ??= _stop.CancelAsync();
        }

        internal async Task ReleaseAsync()
        {
            if (_cancellation is not null)
            {
                try { await _cancellation.ConfigureAwait(false); }
                catch (AggregateException) { } // Exceptions from application token callbacks.
            }
            _stop.Dispose();
        }
    }

    public RpcRouteId RegisterInboundHandler(PeerServiceHandler handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return RegisterInboundWithMetadataHandler(async (context, _) =>
            new Reply(await handler(context).ConfigureAwait(false)));
    }

    internal RpcRouteId RegisterInboundWithMetadataHandler(MetadataHandler handler)
    {
        lock (_gate)
        {
            RequireActiveLocked();
            if (_inboundRoutes is null)
                throw new InvalidOperationException("Inbound Peer RPC dispatch is disabled.");
            return _inboundRoutes.Allocate(handler);
        }
    }

    private void HandleRequest(ProtocolV3FrameHeader header, ReadOnlySequence<byte> payload)
    {
        if (IsLocalId(header.RequestId) || _inboundRoutes is null)
            throw Invalid("Inbound peer request has invalid parity or inbound dispatch is disabled.");
        var oneWay = (header.Flags & ProtocolV2FrameFlags.OneWay) != 0;
        var allowed = ProtocolV2FrameFlags.HasMetadata | ProtocolV2FrameFlags.HasTimeBudget |
            ProtocolV2FrameFlags.Cancellable | (oneWay ? ProtocolV2FrameFlags.OneWay : ProtocolV2FrameFlags.HasReturn);
        if ((header.Flags & ~allowed) != 0)
            throw Invalid("Unsupported peer request flags.");
        var length = payload.Length;
        if (!ProtocolV3FrameParser.TryReadRouteId(ref payload, out var route))
            throw Invalid("Missing or invalid peer route.");

        TimeSpan? budget = null;
        if ((header.Flags & ProtocolV2FrameFlags.HasTimeBudget) != 0)
        {
            var reader = new SequenceReader<byte>(payload);
            if (!reader.TryReadLittleEndian(out long ticks) || ticks < 0)
                throw Invalid("Invalid peer time budget.");
            budget = TimeSpan.FromTicks(Math.Min(ticks, SharpLinkTimer.MaximumDelay.Ticks));
            payload = payload.Slice(sizeof(long));
        }
        var metadata = ProtocolV3FrameParser.ReadOptionalMetadata(ref payload, header.Flags, _limits.MaxMetadataBytes);
        var parent = ExtractParent(ref metadata);
        Inbound call;
        lock (_gate)
        {
            if (_fault is not null)
                return;
            if (_inbound.ContainsKey(header.RequestId))
                throw Invalid("Duplicate active peer request.");
            if (_localGoAway)
            {
                Reject(header.RequestId, oneWay, SharpLinkErrorCode.Unavailable);
                return;
            }
            if (budget == TimeSpan.Zero)
            {
                Reject(header.RequestId, oneWay, SharpLinkErrorCode.DeadlineExceeded);
                return;
            }

            // Only a callback referencing a live local request can use a deeper admission pool.
            // In particular, two saturated outer pools can both execute their first callbacks.
            var depth = 0;
            if (parent.HasValue)
            {
                if (!_pending.TryGetValue(parent.Value, out var pending) || pending.Completion.Task.IsCompleted)
                {
                    Reject(header.RequestId, oneWay, SharpLinkErrorCode.Cancelled);
                    return;
                }
                depth = pending.Depth + 1;
            }

            if (depth > _maxDepth || _inbound.Count >= _inboundLimit || _inboundBytes + length > _bufferBudget)
            {
                Reject(header.RequestId, oneWay, SharpLinkErrorCode.ResourceExhausted);
                return;
            }
            call = new Inbound(header.RequestId, depth, oneWay, budget);
            _inbound.Add(header.RequestId, call);
            _inboundBytes += length;
            _highestAccepted = Math.Max(_highestAccepted, header.RequestId);
        }

        var body = payload.ToArray();
        _ = DispatchAsync(call, route, metadata, body, length);
    }

    private async Task DispatchAsync(Inbound call, RpcRouteId route, SharpLinkMetadata? metadata,
        byte[] body, long length)
    {
        // Even a synchronously blocking application delegate must not occupy the reader.
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        long reserved = 0;
        try
        {
            byte[] response;
            try
            {
                var reply = await ExecuteAsync(call, route, metadata, body).ConfigureAwait(false);
                if (call.OneWay || call.Cancelled)
                    return;
                call.Token.ThrowIfCancellationRequested();
                var size = reply.Body.Length + (reply.Metadata is { Count: > 0 } headers
                    ? 4L + ProtocolV2PayloadCodec.GetMetadataPayloadLength(headers) : 0L);
                lock (_gate)
                {
                    if (size > _limits.MaxFramePayloadBytes || _sendingResponseBytes + size > _bufferBudget)
                        throw Exhausted("Peer response exceeds available send capacity.");
                    reserved = size;
                    _sendingResponseBytes += reserved;
                }
                var writer = new ArrayBufferWriter<byte>((int)size + ProtocolV3Constants.HeaderBytes);
                ProtocolV3FrameWriter.WriteResponseFrame(writer, call.Id, reply.Body.Span,
                    ProtocolV2FrameFlags.HasReturn, RpcFramePriority.UnaryResponse, reply.Metadata,
                    _limits.MaxMetadataBytes);
                response = writer.WrittenSpan.ToArray();
            }
            catch (Exception error)
            {
                if (call.OneWay || call.Cancelled)
                    return;
                var failure = error switch
                {
                    SharpLinkException known => known,
                    OperationCanceledException when call.Token.IsCancellationRequested =>
                        new SharpLinkException(SharpLinkErrorCode.DeadlineExceeded, "Peer time budget expired."),
                    OperationCanceledException => new SharpLinkException(SharpLinkErrorCode.Cancelled, "Call cancelled."),
                    _ => new SharpLinkException(SharpLinkErrorCode.RemoteError, "Peer handler failed.")
                };
                response = EncodeError(call.Id, failure);
            }

            // The execution slot was returned before waiting for response lane capacity or transport flush.
            await _sendScheduler.EnqueueAsync(response, RpcFramePriority.UnaryResponse, _lifetime.Token)
                .ConfigureAwait(false);
        }
        catch (Exception error)
        {
            FaultSession(error);
        }
        finally
        {
            lock (_gate)
            {
                _inbound.Remove(call.Id);
                _inboundBytes -= length;
                _sendingResponseBytes -= reserved;
                PulseLocked();
            }
            await call.ReleaseAsync().ConfigureAwait(false);
        }
    }

    private async ValueTask<Reply> ExecuteAsync(Inbound call, RpcRouteId route, SharpLinkMetadata? metadata, byte[] body)
    {
        var slot = _slots![call.Depth];
        await slot.WaitAsync(call.Token).ConfigureAwait(false);
        try
        {
            call.Token.ThrowIfCancellationRequested();
            if (!_inboundRoutes!.TryEnterDispatch(route, out var handler, out var lease))
                throw new SharpLinkException(SharpLinkErrorCode.NotFound, "Unknown peer route.");
            using (lease)
            {
                _current.Value = call;
                var context = new PeerInboundCallContext(call.Id, route, body, this, call.Token);
                return await handler!(context, metadata).ConfigureAwait(false);
            }
        }
        finally
        {
            _current.Value = null;
            slot.Release();
        }
    }

    private void Reject(ulong id, bool oneWay, SharpLinkErrorCode code)
    {
        if (!oneWay)
            _sendScheduler.Post(EncodeError(id, new SharpLinkException(code, "Peer rejected request.")),
                RpcFramePriority.UnaryResponse);
    }

    private byte[] EncodeError(ulong id, SharpLinkException error, ushort? streamId = null)
    {
        var payload = new ArrayBufferWriter<byte>();
        if (streamId.HasValue)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(payload.GetSpan(2), streamId.Value);
            payload.Advance(2);
        }
        ProtocolV2PayloadCodec.WriteError(payload, error.Code, error.DetailCode, error.Message,
            Math.Min(_limits.MaxFramePayloadBytes - 16, _limits.MaxErrorMessageBytes), out var truncated);
        var flags = ProtocolV2FrameFlags.Error;
        if (truncated)
            flags |= ProtocolV2FrameFlags.Truncated;
        var writer = new ArrayBufferWriter<byte>();
        if (streamId.HasValue)
        {
            ProtocolV3FrameWriter.WriteHeader(writer, ProtocolV2FrameType.StreamComplete, flags,
                RpcFramePriority.BulkStream, payload.WrittenCount, id);
            writer.Write(payload.WrittenSpan);
        }
        else
        {
            ProtocolV3FrameWriter.WriteResponseFrame(writer, id, payload.WrittenSpan, flags);
        }
        return writer.WrittenSpan.ToArray();
    }
}
