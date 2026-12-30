namespace SharpLink.Runtime;

// Retaining a context must not retain a session, service, or pending call. The
// handle points only at a slot and can never modify a subsequent rental.
internal sealed class ResponseMetadataSlot(int limit, bool encode = true) : IResponseMetadataWriter
{
    private readonly Lock _gate = new();
    private bool _trailers;
    private bool _active;
    private bool _written;
    private ReadOnlyMemory<byte> _prefix;
    internal long Generation { get; private set; }

    internal void Open(bool trailers)
    {
        lock (_gate)
        {
            Generation++;
            _trailers = trailers;
            _written = false;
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
            if (_written)
                throw new InvalidOperationException("Response metadata was already set.");
            if (metadata.Count == 0)
                return;
            var length = ProtocolV2PayloadCodec.GetMetadataPayloadLength(metadata);
            if (length > limit)
                throw new SharpLinkException(SharpLinkErrorCode.ResourceExhausted,
                    $"Response metadata exceeds {limit} bytes.");

            if (encode)
            {
                var writer = new ArrayBufferWriter<byte>(checked(sizeof(int) + length));
                BinaryPrimitives.WriteInt32LittleEndian(writer.GetSpan(sizeof(int)), length);
                writer.Advance(sizeof(int));
                ProtocolV2PayloadCodec.WriteMetadata(writer, metadata);
                _prefix = writer.WrittenMemory;
            }
            _written = true;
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
