namespace SharpLink.Runtime;

/// <summary>
/// Experimental demand-driven reader for plaintext TCP. The stream has one
/// physical read at a time and the Pipe owns all segment memory and cursors.
/// Must be wrapped in ReadOwnershipPipeReader: completion waits for physical
/// read consumption and AdvanceTo, and the private completion source is never
/// exposed to a context-aware public consumer.
/// </summary>
internal sealed class RetainedTcpPipeReader : PipeReader
{
    private static readonly System.IO.Pipelines.PipeOptions StorageOptions = new(
        readerScheduler: PipeScheduler.Inline, writerScheduler: PipeScheduler.Inline,
        pauseWriterThreshold: 0, resumeWriterThreshold: 1,
        minimumSegmentSize: StreamTransportConnection.ReadBufferBytes, useSynchronizationContext: false);

    private readonly Stream _stream;
    private readonly Pipe _storage = new(StorageOptions);
    private readonly Lock _cancellationGate = new();
    private readonly ReadCompletion _completion = new();
    private readonly RequestSignal _request = new();
    private Task? _worker;
    private ValueTask<int> _operation;
    private CancellationTokenSource? _internalCancellation;
    private CancellationTokenSource? _operationCancellation;
    private CancellationToken _callerToken;
    private CancellationTokenRegistration _registration;
    private ReadOnlySequence<byte> _currentBuffer;
    private long _remaining;
    private bool _examinedAll;
    private bool _writing;
    private bool _hasResult;
    private bool _eof;
    private bool _completed;

    internal RetainedTcpPipeReader(Stream stream)
    {
        _stream = stream;
    }

    internal Task? WorkerLifetime => _worker;

    public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfCompleted();
        if (cancellationToken.IsCancellationRequested)
            return ValueTask.FromCanceled<ReadResult>(cancellationToken);
        var source = GetCancellationSource();
        if (TryBuffered(source, out var buffered))
            return new(buffered);

        // Start at first physical demand, before acquiring memory or issuing IO.
        // Startup failure cannot orphan an already-issued receive. The worker
        // is idle until a genuinely pending operation is handed to it.
        if (_worker is null)
            StartWorker();

        _operationCancellation = source;
        _callerToken = cancellationToken;
        ValueTask<int> operation;
        try
        {
            if (cancellationToken.CanBeCanceled)
                _registration = cancellationToken.UnsafeRegister(
                    static state => ((RetainedTcpPipeReader)state!).CancelPendingRead(), this);
            var memory = _storage.Writer.GetMemory(1024);
            _writing = true;
            operation = _stream.ReadAsync(memory, source.Token);
        }
        catch (OperationCanceledException error)
        {
            try { return new(HandleCancellation(error)); }
            finally { EndOperation(); }
        }
        catch
        {
            EndOperation();
            throw;
        }

        var awaiter = operation.ConfigureAwait(false).GetAwaiter();
        var pending = _completion.Arm();
        if (awaiter.IsCompleted)
        {
            _completion.DiscardUnpublished();
            return new(FinishRead(awaiter));
        }

        // The already-issued, cancellable socket operation has one consumer.
        // Publish after arming the private result. A worker may finish and
        // a consumer may rearm concurrently; do not touch this generation afterward.
        _operation = operation;
        _request.Publish(true);
        return pending;
    }

    public override bool TryRead(out ReadResult result)
    {
        ThrowIfCompleted();
        return TryBuffered(GetCancellationSource(), out result);
    }

    private bool TryBuffered(CancellationTokenSource source, out ReadResult result)
    {
        if (source.IsCancellationRequested)
        {
            ClearCancellationSource(source);
            result = ReadCanceled();
            return true;
        }

        if (_eof || (_remaining > 0 && !_examinedAll))
        {
            result = ReadCommitted();
            return true;
        }

        result = default;
        return false;
    }

    private void StartWorker()
    {
        // Match the independently calibrated native-await mechanism. Suppress
        // flow at Task.Run so a connection-lifetime Task cannot retain the
        // request's ambient context. Do not schedule a Task per read.
        if (ExecutionContext.IsFlowSuppressed())
            _worker = Task.Run(RunAsync);
        else
        {
            using var flow = ExecutionContext.SuppressFlow();
            _worker = Task.Run(RunAsync);
        }
    }

    private async Task RunAsync()
    {
        while (await _request.WaitAsync().ConfigureAwait(false))
        {
            var operation = _operation;
            _operation = default;
            int count = 0;
            Exception? failure = null;
            try
            {
                // The native compiler await passes the retained Task's
                // state-machine box, not a manually registered Action.
                count = await operation.ConfigureAwait(false);
            }
            catch (Exception error)
            {
                failure = error;
            }

            operation = default;
            FinishPendingRead(count, failure);
            // A new demand may have arrived during result publication.
            // No user continuation runs inline on this worker. The request
            // signal retains demand until this loop consumes it.
        }
    }

    private void FinishPendingRead(int count, Exception? failure)
    {
        ReadResult result = default;
        try
        {
            try
            {
                if (failure is OperationCanceledException canceled)
                {
                    result = HandleCancellation(canceled);
                    failure = null;
                }
                else if (failure is null)
                {
                    try { result = CommitRead(count); }
                    catch (OperationCanceledException error) { result = HandleCancellation(error); }
                }
            }
            finally
            {
                EndOperation();
            }
        }
        catch (Exception error)
        {
            failure = error;
        }

        // Actual receive consumption and caller-registration disposal precede
        // publication. Neither this method nor the worker touches the old
        // generation's storage after the consumer can acquire another read.
        _completion.Publish(result, failure);
    }

    private ReadResult FinishRead(ConfiguredValueTaskAwaitable<int>.ConfiguredValueTaskAwaiter awaiter)
    {
        try
        {
            return CommitRead(awaiter.GetResult());
        }
        catch (OperationCanceledException error)
        {
            return HandleCancellation(error);
        }
        finally
        {
            EndOperation();
        }
    }

    private ReadResult CommitRead(int count)
    {
        FinishWrite(count);
        if (count == 0)
        {
            _eof = true;
            _storage.Writer.Complete();
        }

        return ReadCommitted();
    }

    private ReadResult HandleCancellation(OperationCanceledException error)
    {
        var source = _operationCancellation!;
        FinishWrite(0);
        ClearCancellationSource(source);
        if (_callerToken.IsCancellationRequested)
            throw new OperationCanceledException(error.Message, error, _callerToken);
        if (source.IsCancellationRequested)
            return ReadCanceled();
        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error);
        throw new UnreachableException();
    }

    private void EndOperation()
    {
        try
        {
            FinishWrite(0);
        }
        finally
        {
            // Do not hold the cancellation gate during Dispose: a racing
            // callback may be cancelling this very stream read.
            _registration.Dispose();
            _registration = default;
            _callerToken = default;
            _operationCancellation = null;
        }
    }

    private void FinishWrite(int count)
    {
        if (!_writing)
            return;
        _writing = false;
        _storage.Writer.Advance(count);
        // No prefetch and no pending Pipe read: a physical stream read is the
        // sole producer. The ordinary parser still decides when to read more,
        // including frames larger than the default Pipe backpressure threshold.
        var flush = _storage.Writer.FlushAsync();
        if (!flush.IsCompletedSuccessfully)
            throw new InvalidOperationException("Demand-driven storage flush unexpectedly suspended.");
        var result = flush.Result;
        if (result.IsCanceled || result.IsCompleted)
            throw new InvalidOperationException("Demand-driven storage completed while reading.");
    }

    private ReadResult ReadCommitted()
    {
        if (!_storage.Reader.TryRead(out var result))
            throw new InvalidOperationException("Demand-driven storage has no committed result.");
        _currentBuffer = result.Buffer;
        _hasResult = true;
        return result;
    }

    private ReadResult ReadCanceled()
    {
        _storage.Reader.CancelPendingRead();
        var result = ReadCommitted();
        // Match the stream reader's cancel-next-read contract even after EOF.
        return new ReadResult(result.Buffer, isCanceled: true, isCompleted: false);
    }

    public override void AdvanceTo(SequencePosition consumed) => AdvanceTo(consumed, consumed);

    public override void AdvanceTo(SequencePosition consumed, SequencePosition examined)
    {
        if (!_hasResult)
            throw new InvalidOperationException("No read result to advance.");
        var remaining = _currentBuffer.Slice(consumed).Length;
        var examinedAll = _currentBuffer.Slice(examined).IsEmpty;
        _storage.Reader.AdvanceTo(consumed, examined);
        _currentBuffer = default;
        _remaining = remaining;
        _examinedAll = examinedAll;
        _hasResult = false;
    }

    public override void CancelPendingRead()
    {
        CancellationTokenSource source;
        lock (_cancellationGate)
        {
            if (_completed)
                return;
            source = _internalCancellation ??= new();
        }
        // Cancellation can synchronously complete the stream read. Do not
        // run a completion or user continuation under this gate.
        source.Cancel();
    }

    private CancellationTokenSource GetCancellationSource()
    {
        lock (_cancellationGate)
            return _internalCancellation ??= new();
    }

    private void ClearCancellationSource(CancellationTokenSource source)
    {
        lock (_cancellationGate)
        {
            if (ReferenceEquals(_internalCancellation, source))
                _internalCancellation = null;
        }
        // As in StreamPipeReader, a racing CancelPendingRead may still hold
        // the old source. It has no timer or WaitHandle. Don't dispose it
        // underneath a concurrent Cancel; all registrations are released.
    }

    public override void Complete(Exception? exception = null)
    {
        lock (_cancellationGate)
        {
            if (_completed)
                return;
            _completed = true;
            _internalCancellation = null;
        }
        // The outer reader has drained physical IO and waited for AdvanceTo.
        // Once a result has been published the worker has no further storage
        // access until another demand. A stop request cannot initiate IO.
        try
        {
            if (_worker is not null)
                _request.Publish(false);
        }
        finally
        {
            try
            {
                _storage.Writer.Complete(exception);
            }
            finally
            {
                _storage.Reader.Complete(exception);
            }
        }
    }

    public override async ValueTask CompleteAsync(Exception? exception = null)
    {
        // The production outer owner always uses CompleteAsync. Join even
        // if storage cleanup faults; the stream is disposed after this call.
        try { Complete(exception); }
        finally
        {
            if (_worker is { } worker)
                await worker.ConfigureAwait(false);
        }
    }

    private void ThrowIfCompleted()
    {
        if (_completed)
            throw new InvalidOperationException("The TCP transport reader has completed.");
    }

    // Same request rendezvous as the cross-platform mechanism calibration.
    // The producer publishes exactly one request after acquiring outer read
    // ownership. GetResult resets before starting the receive await; another
    // request cannot be published until the old result has been consumed.
    private sealed class RequestSignal : IValueTaskSource<bool>
    {
        private ManualResetValueTaskSourceCore<bool> _core;

        internal ValueTask<bool> WaitAsync() => new(this, _core.Version);
        internal void Publish(bool work) => _core.SetResult(work);

        bool IValueTaskSource<bool>.GetResult(short token)
        {
            var work = _core.GetResult(token);
            _core.Reset();
            return work;
        }

        ValueTaskSourceStatus IValueTaskSource<bool>.GetStatus(short token) => _core.GetStatus(token);

        void IValueTaskSource<bool>.OnCompleted(Action<object?> continuation, object? state,
            short token, ValueTaskSourceOnCompletedFlags flags) =>
            _core.OnCompleted(continuation, state, token, flags);
    }

    /// <summary>
    /// Single producer/consumer rendezvous for the private configured await.
    /// The outer ownership reader materializes an already-successful result,
    /// and forwards a pending result through its context-aware pooled builder.
    /// No Core Reset can race the previous generation's continuation dispatch.
    /// </summary>
    private sealed class ReadCompletion : IValueTaskSource<ReadResult>, IThreadPoolWorkItem
    {
        private const int Pending = 0;
        private const int Registered = 1;
        private const int Completed = 2;
        private const int Consumed = 3;

        private short _version;
        private int _phase = Consumed;
        private ReadResult _result;
        private System.Runtime.ExceptionServices.ExceptionDispatchInfo? _failure;
        private Action<object?>? _continuation;
        private object? _state;

        internal ValueTask<ReadResult> Arm()
        {
            if (Volatile.Read(ref _phase) != Consumed)
                throw new InvalidOperationException("Previous TCP read has not been consumed.");
            unchecked { _version++; }
            Volatile.Write(ref _phase, Pending);
            return new(this, _version);
        }

        internal void DiscardUnpublished()
        {
            // The socket was already complete at the final status check.
            // Neither the ValueTask nor its callback has been published.
            Debug.Assert(Volatile.Read(ref _phase) == Pending);
            Volatile.Write(ref _phase, Consumed);
        }

        internal void Publish(ReadResult result, Exception? failure)
        {
            _result = result;
            _failure = failure is null ? null :
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure);
            var previous = Interlocked.Exchange(ref _phase, Completed);
            if (previous == Registered)
                QueueContinuation();
            // The worker must never invoke the consumer inline: that consumer
            // can synchronously wait for the next physical read or for the
            // worker's own shutdown. With no registered continuation a
            // synchronous consumer may already have consumed and rearmed.
            // No source access after publication.
        }

        ValueTaskSourceStatus IValueTaskSource<ReadResult>.GetStatus(short token)
        {
            Validate(token);
            return Volatile.Read(ref _phase) != Completed ? ValueTaskSourceStatus.Pending :
                _failure is null ? ValueTaskSourceStatus.Succeeded :
                _failure.SourceException is OperationCanceledException ? ValueTaskSourceStatus.Canceled :
                ValueTaskSourceStatus.Faulted;
        }

        ReadResult IValueTaskSource<ReadResult>.GetResult(short token)
        {
            Validate(token);
            if (Interlocked.CompareExchange(ref _phase, Consumed, Completed) != Completed)
                throw new InvalidOperationException("TCP read is not completed or was consumed.");
            var result = _result;
            var failure = _failure;
            _result = default;
            _failure = null;
            failure?.Throw();
            return result;
        }

        void IValueTaskSource<ReadResult>.OnCompleted(Action<object?> continuation,
            object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        {
            Validate(token);
            ArgumentNullException.ThrowIfNull(continuation);
            if (flags != ValueTaskSourceOnCompletedFlags.None ||
                Volatile.Read(ref _phase) is Registered or Consumed)
                throw new InvalidOperationException("TCP read source requires its private configured await.");

            _continuation = continuation;
            _state = state;
            if (Interlocked.CompareExchange(ref _phase, Registered, Pending) == Completed)
                QueueContinuation();
            // The consumer may already be running. No access after registration.
        }

        // Both completion/registration orders dispatch independently of the
        // retained receive worker. Queue the existing work item (not an Action
        // wrapper), globally so a blocking caller cannot strand its successor
        // on its own local queue. The extra scheduling hop must be remeasured.
        private void QueueContinuation()
            => ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false);

        void IThreadPoolWorkItem.Execute() => Invoke();

        private void Invoke()
        {
            var continuation = _continuation!;
            var state = _state;
            _continuation = null;
            _state = null;
            // The consumer can rearm and queue this same work item before
            // returning (including a synchronous wait). Never access its fields
            // again from this invocation.
            continuation(state);
        }

        private void Validate(short token)
        {
            if (token != _version || Volatile.Read(ref _phase) == Consumed)
                throw new InvalidOperationException("TCP read token is no longer valid.");
        }
    }
}
