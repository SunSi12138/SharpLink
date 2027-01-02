using System.Text;

namespace SharpLink;

// The service may retain its context after dispatch. Keep only the metadata
// and its wire limits here, never the call, its session or the node.
internal sealed class PeerReplyMetadata(long id, bool stream, int maxBody) : IResponseMetadataWriter
{
    private readonly Lock _gate = new();
    private SharpLinkMetadata? _value;
    private bool _closed;

    public void Write(long generation, bool trailers, SharpLinkMetadata metadata)
    {
        lock (_gate)
        {
            if (_closed || generation != id || trailers != stream || _value != null)
                throw new InvalidOperationException("Response metadata is no longer writable.");
            if (metadata.Count == 0) return;
            if (metadata.Count > 128) throw PeerWriter.Capacity();
            long remaining = maxBody - 8;
            foreach (var (key, value) in metadata)
            {
                remaining -= EncodedLength(key) + EncodedLength(value);
                if (remaining < 0) throw PeerWriter.Capacity();
            }
            _value = metadata;
        }
    }

    // BinaryWriter uses a seven-bit length prefix for each UTF-8 string.
    private static long EncodedLength(string value)
    {
        int count = Encoding.UTF8.GetByteCount(value);
        long length = count + 1L;
        while ((count >>= 7) != 0) ++length;
        return length;
    }

    // Encoding can still lose to the deadline. Both paths may read the
    // sealed value, but only the terminal owner clears it with Close.
    internal SharpLinkMetadata? Seal()
    {
        lock (_gate)
        {
            _closed = true;
            return _value;
        }
    }

    internal SharpLinkMetadata? Close()
    {
        lock (_gate)
        {
            _closed = true;
            var value = _value;
            _value = null;
            return value;
        }
    }
}
