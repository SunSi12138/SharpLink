namespace SharpLink.Runtime;

internal sealed partial class RpcSession
{
    private ResponseMetadataStore? _responseMetadata;

    // Only generated methods reading the value context and typed interceptors enter
    // this path. The common no-context path never creates a store or rents a slot.
    internal RpcGeneratedEntryDeadline BindResponseMetadata(
        long requestId, RpcMethodKind kind, in RpcGeneratedEntryDeadline entry)
    {
        var store = Volatile.Read(ref _responseMetadata);
        if (store is null)
        {
            var created = new ResponseMetadataStore(RuntimeContext.Protocol.MaxMetadataBytes,
                RuntimeContext.FlowControl.MaxConcurrentCallsPerConnection);
            store = Interlocked.CompareExchange(ref _responseMetadata, created, null) ?? created;
        }
        var trailers = kind is RpcMethodKind.ServerStreaming or RpcMethodKind.DuplexStreaming;
        var slot = store.Open(requestId, trailers);
        return entry.WithResponseWriter(slot, slot.Generation);
    }

    internal void ReleaseResponseMetadata(long requestId)
        => Volatile.Read(ref _responseMetadata)?.Release(requestId);

    // Retaining a context must not retain a session, service, or pending call. The
    // handle points only at a slot and can never modify a subsequent rental.
    private sealed class ResponseMetadataSlot(int limit) : IResponseMetadataWriter
    {
        private readonly Lock _gate = new();
        private bool _trailers;
        private bool _active;
        private ReadOnlyMemory<byte> _prefix;
        internal long Generation { get; private set; }

        internal void Open(bool trailers)
        {
            lock (_gate)
            {
                Generation++;
                _trailers = trailers;
                _active = true;
            }
        }

        public void Write(long generation, bool trailers, SharpLinkMetadata metadata)
        {
            lock (_gate)
            {
                if (!_active || generation != Generation)
                    throw new InvalidOperationException("The response metadata writer is closed.");
                if (trailers != _trailers)
                    throw new InvalidOperationException(_trailers
                        ? "An output stream carries response trailers."
                        : "A scalar response carries response headers.");
                if (!_prefix.IsEmpty)
                    throw new InvalidOperationException("Response metadata was already set.");
                if (metadata.Count == 0)
                    return;
                var length = ProtocolV2PayloadCodec.GetMetadataPayloadLength(metadata);
                if (length > limit)
                    throw new SharpLinkException(SharpLinkErrorCode.ResourceExhausted,
                        $"Response metadata exceeds {limit} bytes.");

                var writer = new ArrayBufferWriter<byte>(checked(sizeof(int) + length));
                BinaryPrimitives.WriteInt32LittleEndian(writer.GetSpan(sizeof(int)), length);
                writer.Advance(sizeof(int));
                ProtocolV2PayloadCodec.WriteMetadata(writer, metadata);
                _prefix = writer.WrittenMemory;
            }
        }

        internal ReadOnlyMemory<byte> Close(bool? trailers)
        {
            lock (_gate)
            {
                if (trailers.HasValue && trailers.Value != _trailers)
                    return default;
                _active = false;
                var prefix = _prefix;
                _prefix = default;
                return prefix;
            }
        }
    }

    private sealed class ResponseMetadataStore(int limit, int maxRetainedSlots)
    {
        private readonly Lock _gate = new();
        private readonly Dictionary<long, ResponseMetadataSlot> _active = new();
        private readonly Stack<ResponseMetadataSlot> _idle = new();

        internal ResponseMetadataSlot Open(long id, bool trailers)
        {
            lock (_gate)
            {
                if (_active.ContainsKey(id))
                    throw ProtocolV2FrameParser.Violation("Duplicate active response metadata request ID.");
                var slot = _idle.TryPop(out var saved) ? saved : new ResponseMetadataSlot(limit);
                slot.Open(trailers);
                _active.Add(id, slot);
                return slot;
            }
        }

        internal void Release(long id)
        {
            lock (_gate)
            {
                if (!_active.Remove(id, out var slot))
                    return;
                slot.Close(null);
                // Reuse the observed concurrency up to the configured connection limit.
                // Close already detached the encoded bytes, even for an aborted call.
                if (_idle.Count < maxRetainedSlots && slot.Generation != long.MaxValue)
                    _idle.Push(slot);
            }
        }

        // All response paths, including async handlers, ACKs and generated
        // stream errors, converge here before negotiated compression runs.
        internal void Apply(IRpcByteBufferWriter packet, int maxPayloadBytes)
        {
            const int header = ProtocolV3Constants.HeaderBytes;
            var frame = packet.WrittenSpan;
            if (frame.Length < header)
                return;
            var type = (ProtocolV2FrameType)frame[1];
            if (type is not (ProtocolV2FrameType.Response or ProtocolV2FrameType.StreamComplete))
                return;
            var trailers = type == ProtocolV2FrameType.StreamComplete;
            if (trailers && (frame.Length < header + sizeof(ushort) ||
                BinaryPrimitives.ReadUInt16LittleEndian(frame[header..]) != 0))
                return;
            var id = BinaryPrimitives.ReadInt64LittleEndian(frame[8..]);
            ReadOnlyMemory<byte> prefix;
            lock (_gate)
                prefix = _active.TryGetValue(id, out var slot) ? slot.Close(trailers) : default;
            if (prefix.IsEmpty)
                return;

            var payloadBytes = frame.Length - header;
            if (prefix.Length > maxPayloadBytes - payloadBytes)
            {
                // The terminal has already been claimed. Replace an oversized
                // combined response instead of stranding its remote waiter.
                packet.Clear();
                using (packet.BeginPacketScope(type, ProtocolV2FrameFlags.Error, unchecked((ulong)id)))
                {
                    if (trailers)
                    {
                        BinaryPrimitives.WriteUInt16LittleEndian(packet.GetSpan(sizeof(ushort)), 0);
                        packet.Advance(sizeof(ushort));
                    }
                    ProtocolV2PayloadCodec.WriteError(packet, SharpLinkErrorCode.ResourceExhausted,
                        string.Empty, 0, out _);
                }
                return;
            }

            var offset = trailers ? header + sizeof(ushort) : header;
            var bodyBytes = frame.Length - offset;
            _ = packet.GetSpan(prefix.Length);
            packet.Advance(prefix.Length);
            frame = packet.WrittenSpan;
            frame.Slice(offset, bodyBytes).CopyTo(frame[(offset + prefix.Length)..]);
            prefix.Span.CopyTo(frame[offset..]);
            frame[2] |= (byte)ProtocolV2FrameFlags.HasMetadata;
            BinaryPrimitives.WriteInt32LittleEndian(frame[4..], payloadBytes + prefix.Length);
        }
    }
}
