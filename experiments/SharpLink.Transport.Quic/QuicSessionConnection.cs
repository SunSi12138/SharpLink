using System.Buffers;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;

namespace SharpLink.Transport.Quic;

/// <summary>One bidirectional QUIC stream, owned by one SharpLink session.</summary>
public sealed class QuicSessionConnection : ITransportConnection
{
    private readonly SharedConnection _parent;
    private readonly QuicStream _stream;
    private readonly Lock _disposeGate = new();
    private Task? _shutdown;

    internal QuicSessionConnection(SharedConnection parent, QuicStream stream)
    {
        _parent = parent;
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

    public Guid PhysicalConnectionId { get; }
    public long StreamId { get; }
    public string Id { get; }
    public EndPoint LocalEndPoint { get; }
    public EndPoint RemoteEndPoint { get; }
    public PipeReader Input { get; }
    public PipeWriter Output { get; }
    public SslProtocols SslProtocol => _parent.Connection.SslProtocol;
    public SslApplicationProtocol NegotiatedProtocol => _parent.Connection.NegotiatedApplicationProtocol;
    public TlsCipherSuite NegotiatedCipherSuite => _parent.Connection.NegotiatedCipherSuite;

#if NET11_0_OR_GREATER
    // Only the opt-in measurement adapter uses the per-stream scheduling hint.
    internal byte SendPriority => _stream.Priority;

    internal bool TryRotateSendPriority()
    {
        // Serialize both changes with stream disposal. A stop already observed
        // here must leave the normal writer cancellation path in charge.
        lock (_disposeGate)
        {
            if (_shutdown is not null || ((SessionWriter)Output).Stopping)
                return false;
            if (_stream.Priority != QuicStream.DefaultPriority)
                throw new InvalidOperationException("Unexpected initial QUIC stream priority.");
            _stream.Priority = QuicStream.DefaultPriority - 1;
            _stream.Priority = QuicStream.DefaultPriority;
            return true;
        }
    }
#endif

    /// <summary>Reset only this session. The owner must still dispose it.</summary>
    public void Abort() => _stream.Abort(QuicAbortDirection.Both, QuicTransport.StreamError);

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
                await _parent.DisposeAsync().ConfigureAwait(false);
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

    // Only FlushAsync submits data to QUIC. Never resubmit an uncertain write during cleanup.
    // The single producer owns the managed buffer throughout submission, even if stop races it.
    internal sealed class SessionWriter(Stream stream) : PipeWriter
    {
        private static readonly Action<object?> CancelWrite = static state => ((CancellationTokenSource)state!).Cancel();
        private readonly ArrayBufferWriter<byte> _bytes = new();
        private readonly CancellationTokenSource _stop = new();
        private CancellationTokenSource? _idleWrite;
        private int _completed;
#if NET11_0_OR_GREATER
        internal bool Stopping => _stop.IsCancellationRequested || Volatile.Read(ref _completed) != 0;
#endif

        public override bool CanGetUnflushedBytes => true;
        public override long UnflushedBytes => _bytes.WrittenCount;
        public override void Advance(int bytes) => _bytes.Advance(bytes);

        public override Memory<byte> GetMemory(int sizeHint = 0)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _completed) != 0, this);
            return _bytes.GetMemory(sizeHint);
        }

        public override Span<byte> GetSpan(int sizeHint = 0) => GetMemory(sizeHint).Span;
        public override void CancelPendingFlush() => _stop.Cancel();

        public override void Complete(Exception? exception = null)
        {
            if (Interlocked.Exchange(ref _completed, 1) == 0)
            {
                Interlocked.Exchange(ref _idleWrite, null)?.Dispose();
                _stop.Cancel();
            }
        }

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        public override async ValueTask<FlushResult> FlushAsync(CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _completed) != 0, this);
            var flush = Interlocked.Exchange(ref _idleWrite, null) ?? new CancellationTokenSource();
            var succeeded = false;
            try
            {
                // Only the transport sees this token. Consume the write once and detach
                // both cancellation callbacks before making its source available again.
                using (_stop.Token.UnsafeRegister(CancelWrite, flush))
                using (cancellationToken.UnsafeRegister(CancelWrite, flush))
                {
                    await stream.WriteAsync(_bytes.WrittenMemory, flush.Token).ConfigureAwait(false);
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
                _bytes.ResetWrittenCount();
                // The write has completed and neither input can still cancel the source.
                // Drop any remaining transport registrations. Never reset a caller's source.
                if (!succeeded || !flush.TryReset())
                    flush.Dispose();
                else
                {
                    // Complete may have drained the slot while the producer owned it.
                    Interlocked.Exchange(ref _idleWrite, flush);
                    if (Volatile.Read(ref _completed) != 0)
                        Interlocked.Exchange(ref _idleWrite, null)?.Dispose();
                }
            }
        }
    }
}
