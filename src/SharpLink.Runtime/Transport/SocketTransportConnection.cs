namespace SharpLink.Runtime;

// Only plaintext connections use this class. The NetworkStream owns the socket
// for disposal and services the regular PipeReader/PipeWriter contract.
internal sealed class SocketTransportConnection(Socket socket, NetworkStream stream)
    : StreamTransportConnection(stream, socket.LocalEndPoint, socket.RemoteEndPoint), IVectoredWriteTransport
{
    // Stay within the portable minimum vector length on supported sockets.
    internal const int MaxGatherSegments = 16;

    private GatherSend? _idle;
    private int _writing;
    private int _closed;

    protected override void ReleaseOutputResources()
    {
        Interlocked.Exchange(ref _closed, 1);
        Interlocked.Exchange(ref _idle, null)?.Dispose();
    }

    private void BeginWrite(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _closed) != 0, this);
        if (Interlocked.CompareExchange(ref _writing, 1, 0) != 0)
            throw new InvalidOperationException("A socket batch is already in flight.");
    }

    private void RequireEmptyPipe()
    {
        if (Output.CanGetUnflushedBytes && Output.UnflushedBytes != 0)
            throw new InvalidOperationException("Flush buffered pipe bytes before submitting a socket batch.");
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    internal async ValueTask<FlushResult> WriteFrameAsync(ReadOnlyMemory<byte> frame, CancellationToken cancellationToken)
    {
        BeginWrite(cancellationToken);
        try
        {
            RequireEmptyPipe();
            while (!frame.IsEmpty)
            {
                var sent = await socket.SendAsync(frame, SocketFlags.None, cancellationToken).ConfigureAwait(false);
                if (sent == frame.Length)
                    break;
                if (sent <= 0)
                    throw new IOException("Socket closed before the frame was written.");
                frame = frame[sent..];
            }
            return new FlushResult(isCanceled: false, isCompleted: false);
        }
        catch (Exception error) when (cancellationToken.IsCancellationRequested &&
            error is SocketException or ObjectDisposedException)
        {
            throw new OperationCanceledException("Socket write interrupted.", error, cancellationToken);
        }
        finally
        {
            Volatile.Write(ref _writing, 0);
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<FlushResult> WriteVectoredAsync(
        ReadOnlyMemory<ReadOnlyMemory<byte>> segments, CancellationToken cancellationToken = default)
    {
        BeginWrite(cancellationToken);
        GatherSend? gather = null;
        CancellationTokenRegistration interrupt = default;
        try
        {
            RequireEmptyPipe();

            var index = 0;
            var offset = 0;
            while (index < segments.Length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var first = segments.Span[index][offset..];
                if (first.IsEmpty)
                {
                    index++;
                    offset = 0;
                    continue;
                }

                int sent;
                if (index + 1 < segments.Length &&
                    MemoryMarshal.TryGetArray(first, out var array) &&
                    MemoryMarshal.TryGetArray(segments.Span[index + 1], out _))
                {
                    if (gather is null)
                    {
                        gather = Interlocked.Exchange(ref _idle, null) ?? new GatherSend();
                        // SocketAsyncEventArgs has no cancellable scatter/gather
                        // overload. An interrupted batch is terminal for the wire.
                        // Still join completion before returning any frame memory.
                        interrupt = cancellationToken.UnsafeRegister(static state => ((Socket)state!).Dispose(), socket);
                    }
                    sent = await gather.SendAsync(socket, array, segments[(index + 1)..]).ConfigureAwait(false);
                    if (gather.SocketError != SocketError.Success)
                        throw new SocketException((int)gather.SocketError);
                }
                else
                {
                    // The common unary path, also valid for non-array MemoryManager storage.
                    sent = await socket.SendAsync(first, SocketFlags.None, cancellationToken).ConfigureAwait(false);
                }

                if (sent <= 0)
                    throw new IOException("Socket closed before the batch was written.");
                Advance(segments.Span, ref index, ref offset, sent);
            }
            return new FlushResult(isCanceled: false, isCompleted: false);
        }
        catch (Exception error) when (cancellationToken.IsCancellationRequested &&
            error is SocketException or ObjectDisposedException)
        {
            throw new OperationCanceledException("Socket write interrupted.", error, cancellationToken);
        }
        finally
        {
            interrupt.Dispose();
            if (gather is not null)
            {
                gather.ClearBuffers();
                Interlocked.Exchange(ref _idle, gather);
                if (Volatile.Read(ref _closed) != 0)
                    Interlocked.Exchange(ref _idle, null)?.Dispose();
            }
            Volatile.Write(ref _writing, 0);
        }
    }

    // A successful socket submission may stop anywhere, including inside a frame.
    internal static void Advance(ReadOnlySpan<ReadOnlyMemory<byte>> segments, ref int index, ref int offset, int bytes)
    {
        while (bytes > 0)
        {
            var remaining = segments[index].Length - offset;
            if (bytes < remaining)
            {
                offset += bytes;
                return;
            }
            bytes -= remaining;
            index++;
            offset = 0;
        }
    }

    private sealed class GatherSend : SocketAsyncEventArgs, IValueTaskSource<int>
    {
        private readonly List<ArraySegment<byte>> _buffers = new(MaxGatherSegments);
        private ManualResetValueTaskSourceCore<int> _completion = new() { RunContinuationsAsynchronously = true };

        internal GatherSend() : base(unsafeSuppressExecutionContextFlow: true) { }

        internal ValueTask<int> SendAsync(
            Socket destination, ArraySegment<byte> first, ReadOnlyMemory<ReadOnlyMemory<byte>> rest)
        {
            ClearBuffers();
            _buffers.Add(first);
            var total = first.Count;
            foreach (var memory in rest.Span)
            {
                if (_buffers.Count == MaxGatherSegments || memory.Length > int.MaxValue - total ||
                    !MemoryMarshal.TryGetArray(memory, out var segment))
                    break;
                if (!memory.IsEmpty)
                {
                    _buffers.Add(segment);
                    total += segment.Count;
                }
            }
            BufferList = _buffers;
            _completion.Reset();
            return destination.SendAsync(this)
                ? new ValueTask<int>(this, _completion.Version)
                : ValueTask.FromResult(BytesTransferred);
        }

        internal void ClearBuffers()
        {
            BufferList = null;
            _buffers.Clear();
        }

        protected override void OnCompleted(SocketAsyncEventArgs e) => _completion.SetResult(e.BytesTransferred);

        int IValueTaskSource<int>.GetResult(short token) => _completion.GetResult(token);

        ValueTaskSourceStatus IValueTaskSource<int>.GetStatus(short token) => _completion.GetStatus(token);

        void IValueTaskSource<int>.OnCompleted(Action<object?> continuation, object? state, short token,
            ValueTaskSourceOnCompletedFlags flags) => _completion.OnCompleted(continuation, state, token, flags);
    }
}
