using System.IO.Pipelines;
using System.Runtime.CompilerServices;

namespace SharpLink.Transport.Quic;

/// <summary>One bidirectional QUIC stream, owned by one SharpLink session.</summary>
public sealed class QuicSessionConnection : IMultiplexedSessionTransport, IVectoredWriteTransport, IHalfCloseTransport
{
    private readonly SharedConnection _parent;
    private readonly QuicStream _stream;
    private readonly SemaphoreSlim? _capacity;
    private readonly Lock _disposeGate = new();
    private Task? _shutdown;

    internal QuicSessionConnection(SharedConnection parent, QuicStream stream, SemaphoreSlim? capacity)
    {
        _parent = parent;
        _capacity = capacity;
        _stream = stream;
        PhysicalConnectionId = parent.Id;
        StreamId = stream.Id;
        Id = $"{PhysicalConnectionId:N}/{StreamId}";
        LocalEndPoint = parent.Connection.LocalEndPoint;
        RemoteEndPoint = parent.Connection.RemoteEndPoint;
        Input = new SessionReader(PipeReader.Create(stream,
            new StreamPipeReaderOptions(bufferSize: 16 * 1024, leaveOpen: true)));
        Output = new SessionWriter(stream);
    }

    /// <summary>Identifier of the shared parent in this process.</summary>
    public Guid PhysicalConnectionId { get; }
    /// <summary>QUIC bidirectional stream identifier within this parent.</summary>
    public long StreamId { get; }
    /// <inheritdoc />
    public string Id { get; }
    /// <inheritdoc />
    public EndPoint LocalEndPoint { get; }
    /// <inheritdoc />
    public EndPoint RemoteEndPoint { get; }
    /// <inheritdoc />
    public PipeReader Input { get; }
    /// <inheritdoc />
    public PipeWriter Output { get; }
    ValueTask<FlushResult> IVectoredWriteTransport.WriteVectoredAsync(
        ReadOnlyMemory<ReadOnlyMemory<byte>> segments, CancellationToken cancellationToken)
        => ((SessionWriter)Output).WriteVectoredAsync(segments, cancellationToken);

    internal QuicConnection ParentConnection => _parent.Connection;

    /// <summary>Negotiated TLS version.</summary>
    public SslProtocols SslProtocol => ParentConnection.SslProtocol;
    /// <summary>Negotiated application protocol.</summary>
    public SslApplicationProtocol NegotiatedProtocol => ParentConnection.NegotiatedApplicationProtocol;
    /// <summary>TLS cipher suite selected for the parent.</summary>
    public TlsCipherSuite NegotiatedCipherSuite => ParentConnection.NegotiatedCipherSuite;

    /// <inheritdoc />
    public ValueTask CompleteWritesAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Output.UnflushedBytes != 0) throw new InvalidOperationException("Flush the session before half-closing.");
        _stream.CompleteWrites();
        Output.Complete();
        return default;
    }

    /// <summary>Reset only this session. The owner must still dispose it.</summary>
    public void Abort()
    {
        try
        {
            _stream.Abort(QuicAbortDirection.Both, QuicTransport.StreamError);
        }
        finally
        {
            Output.Complete();
        }
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        lock (_disposeGate)
            return new ValueTask(_shutdown ??= StopAsync());
    }

    private async Task StopAsync()
    {
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        try
        {
            try
            {
                Output.Complete();
            }
            finally
            {
                await Input.CompleteAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            try
            {
                await _stream.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                try { await _parent.DisposeAsync().ConfigureAwait(false); }
                finally { _capacity?.Release(); }
            }
        }
    }

    // A returned ReadResult still owns pooled memory until the parser calls AdvanceTo.
    // Shutdown can race either a pending read or dispatch of a frame from that result.
    internal sealed class SessionReader(PipeReader inner) : PipeReader
    {
        private const int Idle = 0;
        private const int Reading = 1;
        private const int Closed = 2;

        private int _state;
        private readonly Lock _gate = new();
        private Task? _completion;
        private TaskCompletionSource? _drained;

        private void Acquire()
        {
            var previous = Interlocked.CompareExchange(ref _state, Reading, Idle);
            ObjectDisposedException.ThrowIf(previous == Closed, this);
            if (previous != Idle)
                throw new InvalidOperationException("A read is still outstanding.");
        }

        private void Release()
        {
            if (Interlocked.CompareExchange(ref _state, Idle, Reading) == Closed)
                _drained!.SetResult();
        }

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        public override async ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            Acquire();
            try
            {
                return await inner.ReadAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                Release();
                throw;
            }
        }

        public override bool TryRead(out ReadResult result)
        {
            Acquire();
            var held = false;
            try
            {
                return held = inner.TryRead(out result);
            }
            finally
            {
                if (!held)
                    Release();
            }
        }

        public override void AdvanceTo(SequencePosition consumed) => AdvanceTo(consumed, consumed);

        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined)
        {
            try
            {
                inner.AdvanceTo(consumed, examined);
            }
            finally
            {
                Release();
            }
        }

        public override void CancelPendingRead() => inner.CancelPendingRead();
        public override void Complete(Exception? exception = null) => _ = CompleteAsync(exception);

        public override ValueTask CompleteAsync(Exception? exception = null)
        {
            lock (_gate)
                return new ValueTask(_completion ??= FinishAsync(exception));
        }

        private async Task FinishAsync(Exception? exception)
        {
            // Close admission before yielding. If a read may still own the lease, publish
            // its waiter before the exchange so Release either wins or sees the waiter.
            Task? wait = null;
            if (Interlocked.CompareExchange(ref _state, Closed, Idle) == Reading)
            {
                _drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                if (Interlocked.Exchange(ref _state, Closed) == Reading)
                    wait = _drained.Task;
            }

            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            if (wait is not null)
            {
                inner.CancelPendingRead();
                await wait.ConfigureAwait(false);
            }
            await inner.CompleteAsync(exception).ConfigureAwait(false);
        }
    }

    // Both output paths share one writer. Never replay an uncertain write during cleanup.
    // The single producer owns the managed buffer throughout submission, even if stop races it.
    internal sealed class SessionWriter(Stream stream) : PipeWriter
    {
        private static readonly Action<object?> CancelWrite = static state => ((CancellationTokenSource)state!).Cancel();

        // Leave room for a 64 KiB payload plus framing. A large burst must not set
        // the permanent capacity of every long-lived session.
        private const int MaxRetainedBytes = 80 * 1024;

        private sealed class WriteBuffer
        {
            private byte[] _regular = [];
            private byte[] _active = [];

            // Only this session can reuse a burst buffer, and only until the GC collects it.
            private WeakReference<byte[]>? _large;

            internal int WrittenCount { get; private set; }
            internal ReadOnlyMemory<byte> Written => _active.AsMemory(0, WrittenCount);
            internal int Capacity => _active.Length;

            internal Memory<byte> GetMemory(int sizeHint)
            {
                EnsureCapacity(sizeHint);
                return _active.AsMemory(WrittenCount);
            }

            internal Span<byte> GetSpan(int sizeHint)
            {
                EnsureCapacity(sizeHint);
                return _active.AsSpan(WrittenCount);
            }

            private void EnsureCapacity(int sizeHint)
            {
                ArgumentOutOfRangeException.ThrowIfNegative(sizeHint);
                sizeHint = Math.Max(1, sizeHint);
                if (sizeHint > _active.Length - WrittenCount)
                    Grow(checked(WrittenCount + sizeHint));
            }

            private void Grow(int required)
            {
                byte[] next;
                if (required <= MaxRetainedBytes)
                {
                    // Match ArrayBufferWriter growth for ordinary batches. A
                    // larger hint can still leave room for the next frame.
                    var growBy = Math.Max(required - WrittenCount, _regular.Length);
                    var capacity = Math.Clamp(_regular.Length + growBy, 256, MaxRetainedBytes);
                    next = _regular = new byte[capacity];
                }
                else if (_large is not null && _large.TryGetTarget(out var cached) && cached.Length >= required)
                {
                    next = cached;
                }
                else
                {
                    // The send pump requests one complete batch. Grow geometrically
                    // only for producers appending to an already large batch.
                    var capacity = _active.Length > MaxRetainedBytes
                        ? Math.Max(required, (int)Math.Min(Array.MaxLength, 2L * _active.Length))
                        : required;
                    next = new byte[capacity];
                    if (_large is null)
                        _large = new WeakReference<byte[]>(next);
                    else
                        _large.SetTarget(next);
                }

                _active.AsSpan(0, WrittenCount).CopyTo(next);
                _active = next;
            }

            internal void Advance(int count)
            {
                if ((uint)count > (uint)(_active.Length - WrittenCount))
                    throw new ArgumentOutOfRangeException(nameof(count));
                WrittenCount += count;
            }

            internal void Reset()
            {
                WrittenCount = 0;
                _active = _regular;
            }
        }

        private WriteBuffer? _buffer = new();
        private readonly CancellationTokenSource _stop = new();
        private CancellationTokenSource? _idleWrite;
        private int _pendingBytes;
        private int _writing;

        private WriteBuffer Buffer =>
            Volatile.Read(ref _buffer) ?? throw new ObjectDisposedException(nameof(SessionWriter));

        internal CancellationToken Stopping => _stop.Token;
        internal int RetainedBufferCapacityForTests => Volatile.Read(ref _buffer)?.Capacity ?? 0;
        public override bool CanGetUnflushedBytes => true;
        public override long UnflushedBytes => Math.Max(
            Volatile.Read(ref _buffer)?.WrittenCount ?? 0, Volatile.Read(ref _pendingBytes));
        public override void Advance(int bytes) => Buffer.Advance(bytes);
        public override Memory<byte> GetMemory(int sizeHint = 0) => Buffer.GetMemory(sizeHint);
        public override Span<byte> GetSpan(int sizeHint = 0) => Buffer.GetSpan(sizeHint);
        public override void CancelPendingFlush() => _stop.Cancel();

        public override void Complete(Exception? exception = null)
        {
            // A producer may still be copying into GetSpan, or awaiting the stream.
            // Detach without mutating the producer's buffer or returning exposed memory to a pool.
            if (Interlocked.Exchange(ref _buffer, null) is not null)
            {
                Interlocked.Exchange(ref _idleWrite, null)?.Dispose();
                _stop.Cancel();
            }
        }

        public override ValueTask<FlushResult> FlushAsync(CancellationToken cancellationToken = default)
            => SubmitAsync(default, cancellationToken);

        internal ValueTask<FlushResult> WriteVectoredAsync(
            ReadOnlyMemory<ReadOnlyMemory<byte>> segments, CancellationToken cancellationToken = default)
            => SubmitAsync(segments, cancellationToken);

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        private async ValueTask<FlushResult> SubmitAsync(
            ReadOnlyMemory<ReadOnlyMemory<byte>> segments, CancellationToken cancellationToken)
        {
            var buffer = Buffer;
            var bytes = buffer.WrittenCount;
            if (!segments.IsEmpty && bytes != 0)
                throw new InvalidOperationException("Flush buffered pipe bytes before submitting a QUIC batch.");
            for (var index = 0; index < segments.Length; index++)
                bytes = checked(bytes + segments.Span[index].Length);
            if (Interlocked.CompareExchange(ref _writing, 1, 0) != 0)
                throw new InvalidOperationException("A QUIC batch is already in flight.");
            // Complete can detach _buffer while the stream still owns these bytes.
            Volatile.Write(ref _pendingBytes, bytes);
            var flush = Interlocked.Exchange(ref _idleWrite, null) ?? new CancellationTokenSource();
            var succeeded = false;
            try
            {
                // Only the transport sees this token. Consume the write once and detach
                // both cancellation callbacks before making its source available again.
                using (_stop.Token.UnsafeRegister(CancelWrite, flush))
                using (cancellationToken.UnsafeRegister(CancelWrite, flush))
                {
                    if (segments.IsEmpty)
                    {
                        await stream.WriteAsync(buffer.Written, flush.Token).ConfigureAwait(false);
                    }
                    else
                    {
                        // QuicStream takes one memory at a time. Borrow each frame
                        // directly, with one cancellation scope for the entire batch.
                        for (var index = 0; index < segments.Length; index++)
                        {
                            var segment = segments.Span[index];
                            if (segment.IsEmpty)
                                continue;
                            flush.Token.ThrowIfCancellationRequested();
                            await stream.WriteAsync(segment, flush.Token).ConfigureAwait(false);
                        }
                    }
                }
                succeeded = true;
                return new FlushResult(isCanceled: false, isCompleted: false);
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                return new FlushResult(isCanceled: true, isCompleted: false);
            }
            finally
            {
                buffer.Reset();
                Volatile.Write(ref _pendingBytes, 0);
                // The write has completed and neither input can still cancel the source.
                // Drop any remaining transport registrations. Never reset a caller's source.
                if (!succeeded || !flush.TryReset())
                    flush.Dispose();
                else
                {
                    // Complete may have drained the slot while the producer owned it.
                    Interlocked.Exchange(ref _idleWrite, flush);
                    if (Volatile.Read(ref _buffer) is null)
                        Interlocked.Exchange(ref _idleWrite, null)?.Dispose();
                }
                Volatile.Write(ref _writing, 0);
            }
        }
    }
}
