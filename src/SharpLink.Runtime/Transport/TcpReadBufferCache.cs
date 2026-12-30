namespace SharpLink.Runtime;

// A deferred TCP read can resume on a different worker for every packet.
// Keep at most 64 idle blocks (1 MiB) across all default readers, independent
// of connection count. Only a real rent allocates a block.
internal sealed class TcpReadBufferCache
{
    internal const int Capacity = 64;
    internal static readonly TcpReadBufferCache Shared = new();

    private readonly Slot[] _slots = new Slot[Capacity];
    private readonly ArrayPool<byte> _arrays;

    internal TcpReadBufferCache(ArrayPool<byte>? arrays = null)
        => _arrays = arrays ?? ArrayPool<byte>.Shared;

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
        return new Block(reader, _arrays);
    }

    private void Return(Block block)
    {
        // A single large frame can span more segments than the idle cache
        // holds. Recycle that excess without increasing our retention limit.
        if (block.Buffer.Length == StreamTransportConnection.ReadBufferBytes && TryCache(block))
            return;
        _arrays.Return(block.Buffer, clearArray: true);
    }

    private bool TryCache(Block block)
    {
        var home = Thread.GetCurrentProcessorId();
        for (var i = 0; i < Capacity; i++)
        {
            ref var slot = ref _slots[(home + i) & (Capacity - 1)].Value;
            // A successful exchange transfers ownership immediately.
            if (Volatile.Read(ref slot) is null && Interlocked.CompareExchange(ref slot, block, null) is null)
                return true;
        }
        return false;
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

    private sealed class Block : IMemoryOwner<byte>
    {
        private ReadPool _reader;
        internal readonly byte[] Buffer;

        internal Block(ReadPool reader, ArrayPool<byte> arrays)
        {
            _reader = reader;
            Buffer = arrays.Rent(StreamTransportConnection.ReadBufferBytes);
            // Even the unused part of a rented array can be observed through
            // MemoryMarshal.TryGetArray on a short read.
            Buffer.AsSpan().Clear();
        }

        public Memory<byte> Memory => Buffer.AsMemory(0, StreamTransportConnection.ReadBufferBytes);

        internal void Assign(ReadPool next)
        {
            // The same reader can reuse its storage. Clear before another reader
            // receives even a short slice of this array.
            if (ReferenceEquals(_reader, next))
                return;

            Buffer.AsSpan().Clear();
            _reader = next;
        }

        public void Dispose() => _reader.Return(this);
    }
}
