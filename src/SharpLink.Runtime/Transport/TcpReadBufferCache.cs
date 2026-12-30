namespace SharpLink.Runtime;

// A deferred TCP read can resume on a different worker for every packet.
// Keep at most 64 idle blocks (1 MiB) across all default readers, independent
// of connection count. Only a real rent allocates a block.
internal sealed class TcpReadBufferCache
{
    internal const int Capacity = 64;
    internal static readonly TcpReadBufferCache Shared = new();

    private readonly Slot[] _slots = new Slot[Capacity];

    internal PipeReader CreateReader(Stream stream, MemoryPool<byte>? pool = null)
        => PipeReader.Create(stream, new StreamPipeReaderOptions(
            pool: pool ?? new ReadPool(this), bufferSize: StreamTransportConnection.ReadBufferBytes,
            leaveOpen: true, useZeroByteReads: true));

    private Block Rent(ReadPool reader)
    {
        var home = Thread.GetCurrentProcessorId();
        for (var i = 0; i < Capacity; i++)
        {
            ref var slot = ref _slots[(home + i) & (Capacity - 1)].Value;
            if (Volatile.Read(ref slot) is not null && Interlocked.Exchange(ref slot, null) is { } block)
            {
                block.Assign(reader);
                return block;
            }
        }
        return new Block(reader);
    }

    private void Return(Block block)
    {
        var home = Thread.GetCurrentProcessorId();
        for (var i = 0; i < Capacity; i++)
        {
            ref var slot = ref _slots[(home + i) & (Capacity - 1)].Value;
            // A successful exchange transfers ownership immediately.
            if (Volatile.Read(ref slot) is null && Interlocked.CompareExchange(ref slot, block, null) is null)
                return;
        }
    }

    [StructLayout(LayoutKind.Explicit, Size = 64)]
    private struct Slot
    {
        [FieldOffset(0)]
        internal Block? Value;
    }

    // This identity has no link back to the stream, connection or caller. Only
    // StreamPipeReader receives an owner, released once per consumed segment.
    private sealed class ReadPool(TcpReadBufferCache cache) : MemoryPool<byte>
    {
        public override int MaxBufferSize => StreamTransportConnection.ReadBufferBytes;

        public override IMemoryOwner<byte> Rent(int minBufferSize = -1)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(minBufferSize, -1);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(minBufferSize, MaxBufferSize);
            return cache.Rent(this);
        }

        internal void Return(Block block) => cache.Return(block);

        protected override void Dispose(bool disposing) { }
    }

    private sealed class Block(ReadPool reader) : IMemoryOwner<byte>
    {
        private readonly byte[] _buffer = new byte[StreamTransportConnection.ReadBufferBytes];
        private ReadPool _reader = reader;

        public Memory<byte> Memory => _buffer;

        internal void Assign(ReadPool next)
        {
            // The same reader can reuse its storage. Clear before another reader
            // receives even a short slice of this array.
            if (ReferenceEquals(_reader, next))
                return;

            _buffer.AsSpan().Clear();
            _reader = next;
        }

        public void Dispose() => _reader.Return(this);
    }
}
