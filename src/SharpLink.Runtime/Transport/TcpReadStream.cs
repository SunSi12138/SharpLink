namespace SharpLink.Runtime;

// StreamPipeReader can probe with an empty read before renting its next 16 KiB
// buffer. Never pay a readiness syscall for every frame of a sustained exchange.
// Only the transport's single reader touches the counters below. The connection
// still owns the NetworkStream, including disposal and cancellation during a read.
internal sealed class TcpReadStream(NetworkStream source) : Stream
{
    private ProbePolicy _policy;

    internal static PipeReader CreateReader(NetworkStream socket, MemoryPool<byte>? pool = null)
        => PipeReader.Create(new TcpReadStream(socket), new StreamPipeReaderOptions(
            pool: pool, bufferSize: StreamTransportConnection.ReadBufferBytes, leaveOpen: true,
            useZeroByteReads: true));

    internal struct ProbePolicy
    {
        private const int WarmReads = 32;
        private const int QuietMilliseconds = 100;
        private long _previous;
        private int _count;

        public bool ShouldWait(long now)
        {
            if (now - _previous >= QuietMilliseconds)
                _count = 0;
            _previous = now;
            if (_count >= WarmReads)
                return false;
            _count++;
            return true;
        }
    }

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        // StreamPipeReader follows a completed empty probe with a real read.
        if (buffer.IsEmpty && !_policy.ShouldWait(Environment.TickCount64))
        {
            cancellationToken.ThrowIfCancellationRequested();
            return default;
        }
        return source.ReadAsync(buffer, cancellationToken);
    }

    public override bool CanRead => source.CanRead;
    public override bool CanWrite => false;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count) => source.Read(buffer, offset, count);
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
