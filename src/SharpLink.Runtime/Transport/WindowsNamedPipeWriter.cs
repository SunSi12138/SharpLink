namespace SharpLink.Runtime;

/// <summary>
/// Per-connection <see cref="PipeWriter"/> for Windows asynchronous <see cref="PipeStream"/>
/// connections. Drives <see cref="Stream.WriteAsync(ReadOnlyMemory{byte}, CancellationToken)"/>
/// from a single persistent async loop so its compiler-generated <c>IAsyncStateMachineBox</c>
/// is allocated once per connection, avoiding both <see cref="PipeWriter.Create(Stream, StreamPipeWriterOptions)"/>
/// TLS state-machine cache misses across IOCP threads and <c>QueueUserWorkItemCallbackDefaultContext</c>
/// allocations on <c>PipeStream</c>'s asynchronous completions.
/// </summary>
internal sealed class WindowsNamedPipeWriter : PipeWriter
{
    private const int DefaultBufferBytes = 16 * 1024;
    private const int MaxRetainedBufferBytes = BufferWriterPoolOptions.MaximumRetainedCapacityBytes;

    private readonly Stream _stream;
    private readonly Lock _cancelGate = new();
    private readonly InlineAsyncPulse _wake = new();
    private readonly FlushSlot _slotA = new();
    private readonly FlushSlot _slotB = new();
    private readonly Task _writeLoopTask;
    private CancellationTokenSource? _cancelCts = new();
    private CancellationToken _registeredToken;
    private CancellationTokenRegistration _registeredTokenHandle;
    private byte[]? _buffer;
    private int _buffered;
    private bool _completed;
    private bool _cancelRequested;
    private CancellationToken _pumpLifetime;
    private bool _pumpWriteSubmitted;
    private Task? _pumpStopped;
    private ReadOnlyMemory<byte> _pendingPayload;
    private bool _pendingClearsBuffered;
    private CancellationToken _pendingCallerToken;
    private CancellationToken _pendingWriteToken;
    private FlushSlot? _pendingSlot;

    internal WindowsNamedPipeWriter(Stream stream)
    {
        _stream = stream ?? throw new ArgumentNullException(nameof(stream));
        _writeLoopTask = RunWriteLoopAsync();
    }

    internal void BindSendPump(CancellationToken lifetime, Task stopped)
    {
        _pumpLifetime = lifetime;
        _pumpStopped = stopped;
    }

    // A canceled pump can still be copying a queued batch, even when it has
    // no physical write outstanding. Only its exit ends ownership of GetSpan.
    internal Task? CaptureCanceledPump(out bool interruptWrite)
    {
        lock (_cancelGate)
        {
            var canceled = _pumpLifetime.IsCancellationRequested;
            interruptWrite = canceled && _pumpWriteSubmitted;
            return canceled ? _pumpStopped : null;
        }
    }

    private void FinishPumpWrite(CancellationToken callerToken, bool canceled)
    {
        if (!callerToken.CanBeCanceled || callerToken != _pumpLifetime)
            return;

        lock (_cancelGate)
        {
            // A submitted stream write can report cancellation after committing
            // a prefix. Stream.WriteAsync exposes no safe offset for resumption.
            if (canceled)
                _buffered = 0;
            _pumpWriteSubmitted = false;
        }
    }

    public override bool CanGetUnflushedBytes => true;
    public override long UnflushedBytes => _buffered;
    internal int RetainedBufferCapacityForTests => Volatile.Read(ref _buffer)?.Length ?? 0;

    public override Memory<byte> GetMemory(int sizeHint = 0)
    {
        ObjectDisposedException.ThrowIf(_completed, this);
        ArgumentOutOfRangeException.ThrowIfNegative(sizeHint);
        EnsureWriteCapacity(Math.Max(sizeHint, 1));
        return _buffer.AsMemory(_buffered);
    }

    public override Span<byte> GetSpan(int sizeHint = 0) => GetMemory(sizeHint).Span;

    public override void Advance(int bytes)
    {
        if (bytes < 0 || (_buffer is null ? bytes != 0 : bytes > _buffer.Length - _buffered))
            throw new ArgumentOutOfRangeException(nameof(bytes));
        _buffered += bytes;
    }

    internal Action? BeforeSubmitWriteForTests { get; set; }
    internal Action? BeforeCancelPendingFlushInvokeForTests { get; set; }
    internal Action? BeforeDisposeOldRegistrationForTests { get; set; }

    public override ValueTask<FlushResult> WriteAsync(
        ReadOnlyMemory<byte> source,
        CancellationToken cancellationToken = default)
    {
        if (_completed)
            return new ValueTask<FlushResult>(new FlushResult(isCanceled: false, isCompleted: true));
        if (cancellationToken.IsCancellationRequested)
            return ValueTask.FromCanceled<FlushResult>(cancellationToken);
        if (source.IsEmpty)
            return FlushAsync(cancellationToken);

        // Consume any pending CancelPendingFlush() before reading/copying external source bytes.
        if (!TryPrepareCancellation(cancellationToken, out var writeToken))
            return new ValueTask<FlushResult>(new FlushResult(isCanceled: true, isCompleted: false));

        if (_buffered == 0)
        {
            // Write external source directly without copying into _buffer so a pre-I/O or
            // zero-byte cancellation can never leave unsubmitted external bytes in _buffer.
            return SubmitPreparedFlushAsync(
                source,
                clearsBufferedOnSuccess: false,
                cancellationToken,
                writeToken);
        }

        // Preserve _buffered at prefixLength until physical WriteAsync succeeds so any
        // pre-I/O or zero-byte cancellation keeps only the previously Advance'd prefix.
        var prefixLength = _buffered;
        EnsureWriteCapacity(source.Length);
        source.Span.CopyTo(_buffer.AsSpan(prefixLength));
        return SubmitPreparedFlushAsync(
            _buffer.AsMemory(0, prefixLength + source.Length),
            clearsBufferedOnSuccess: true,
            cancellationToken,
            writeToken);
    }

    public override ValueTask<FlushResult> FlushAsync(CancellationToken cancellationToken = default)
    {
        if (_completed)
            return new ValueTask<FlushResult>(new FlushResult(isCanceled: false, isCompleted: true));
        if (cancellationToken.IsCancellationRequested)
            return ValueTask.FromCanceled<FlushResult>(cancellationToken);
        if (_buffered == 0)
            return new ValueTask<FlushResult>(new FlushResult(isCanceled: TakeCancelRequested(), isCompleted: false));

        if (!TryPrepareCancellation(cancellationToken, out var writeToken))
            return new ValueTask<FlushResult>(new FlushResult(isCanceled: true, isCompleted: false));

        return SubmitPreparedFlushAsync(
            _buffer.AsMemory(0, _buffered),
            clearsBufferedOnSuccess: true,
            cancellationToken,
            writeToken);
    }

    private ValueTask<FlushResult> SubmitPreparedFlushAsync(
        ReadOnlyMemory<byte> payload,
        bool clearsBufferedOnSuccess,
        CancellationToken cancellationToken,
        CancellationToken writeToken)
    {
        BeforeSubmitWriteForTests?.Invoke();
        if (cancellationToken.IsCancellationRequested || writeToken.IsCancellationRequested)
        {
            // A concurrent CancelPendingFlush belongs to this prepared write even when
            // caller cancellation wins. Never forward it to the next write or completion.
            TakeCancelRequested();
            if (cancellationToken.IsCancellationRequested)
                return ValueTask.FromCanceled<FlushResult>(cancellationToken);
            return new ValueTask<FlushResult>(new FlushResult(isCanceled: true, isCompleted: false));
        }

        if (cancellationToken.CanBeCanceled && cancellationToken == _pumpLifetime)
        {
            lock (_cancelGate)
            {
                // Pair the last pre-submission check with terminal cleanup's
                // snapshot. No new pump write can start after it observed idle.
                if (cancellationToken.IsCancellationRequested || writeToken.IsCancellationRequested || _cancelRequested)
                {
                    _cancelRequested = false;
                    return cancellationToken.IsCancellationRequested
                        ? ValueTask.FromCanceled<FlushResult>(cancellationToken)
                        : new ValueTask<FlushResult>(new FlushResult(isCanceled: true, isCompleted: false));
                }
                _pumpWriteSubmitted = true;
            }
        }

        var slot = _slotA.TryAcquire() ? _slotA : _slotB.TryAcquire() ? _slotB : null;
        if (slot is null)
            return FlushFallbackAsync(payload, clearsBufferedOnSuccess, cancellationToken, writeToken);

        var operation = slot.Prepare();
        _pendingPayload = payload;
        _pendingClearsBuffered = clearsBufferedOnSuccess;
        _pendingCallerToken = cancellationToken;
        _pendingWriteToken = writeToken;
        _pendingSlot = slot;
        _wake.Pulse();
        return operation;
    }

    public override void CancelPendingFlush()
    {
        CancellationTokenSource? toCancel;
        CancellationTokenRegistration registrationToDispose = default;
        lock (_cancelGate)
        {
            if (_completed)
                return;
            _cancelRequested = true;
            // Detach the current CTS under the lock so no future flush can ever inherit
            // a CTS that this CancelPendingFlush call is about to cancel after unlocking.
            toCancel = _cancelCts;
            _cancelCts = null;
            if (toCancel is not null)
            {
                registrationToDispose = _registeredTokenHandle;
                _registeredTokenHandle = default;
                _registeredToken = default;
            }
        }

        registrationToDispose.Dispose();
        BeforeCancelPendingFlushInvokeForTests?.Invoke();
        if (toCancel is not null)
            TryCancel(toCancel);
    }

    public override void Complete(Exception? exception = null)
    {
        try
        {
            if (exception is null && !_completed && _buffered > 0 && _buffer is { } buffer)
            {
                var count = _buffered;
                _stream.Write(buffer, 0, count);
                _buffered = 0;
                ReleaseBufferIfOversized();
            }
        }
        finally
        {
            CompleteCore(waitForLoop: false);
        }
    }

    public override async ValueTask CompleteAsync(Exception? exception = null)
    {
        try
        {
            if (exception is null && !_completed && _buffered > 0)
            {
                // Like Complete(), drain an advanced tail despite an idle cancellation.
                // Once submitted, a canceled stream write may have made partial progress.
                TakeCancelRequested();
                var result = await FlushAsync().ConfigureAwait(false);
                if (result.IsCanceled)
                    throw new OperationCanceledException("The final pipe write was canceled.");
            }
        }
        finally
        {
            CompleteCore(waitForLoop: false);
            try
            {
                await _writeLoopTask.ConfigureAwait(false);
            }
            catch
            {
            }
            ReturnBuffer();
        }
    }

    private void CompleteCore(bool waitForLoop)
    {
        CancellationTokenSource? ctsToDispose;
        CancellationTokenRegistration registrationToDispose;
        lock (_cancelGate)
        {
            if (_completed)
                return;
            _completed = true;
            ctsToDispose = _cancelCts;
            _cancelCts = null;
            registrationToDispose = _registeredTokenHandle;
            _registeredTokenHandle = default;
            _registeredToken = default;
        }

        registrationToDispose.Dispose();
        if (ctsToDispose is not null)
            TryCancel(ctsToDispose);
        _wake.Complete();
        if (waitForLoop)
        {
            try { _writeLoopTask.GetAwaiter().GetResult(); }
            catch { }
        }
        ctsToDispose?.Dispose();
        if (_writeLoopTask.IsCompleted)
            ReturnBuffer();
    }

    private async Task RunWriteLoopAsync()
    {
        try
        {
            while (await _wake.WaitAsync().ConfigureAwait(false))
            {
                var payload = _pendingPayload;
                var clearsBuffered = _pendingClearsBuffered;
                var callerToken = _pendingCallerToken;
                var writeToken = _pendingWriteToken;
                var slot = _pendingSlot;
                _pendingPayload = default;
                _pendingClearsBuffered = false;
                _pendingCallerToken = default;
                _pendingWriteToken = default;
                _pendingSlot = null;
                if (slot is null)
                    continue;

                try
                {
                    await _stream.WriteAsync(payload, writeToken).ConfigureAwait(false);
                    FinishSuccessfulWrite(clearsBuffered);
                    FinishPumpWrite(callerToken, canceled: false);
                    slot.CompleteResult(new FlushResult(isCanceled: false, isCompleted: false));
                }
                catch (OperationCanceledException error)
                {
                    TakeCancelRequested();
                    FinishPumpWrite(callerToken, canceled: true);
                    if (callerToken.IsCancellationRequested)
                        slot.CompleteException(new OperationCanceledException(error.Message, error, callerToken));
                    else
                        slot.CompleteResult(new FlushResult(isCanceled: true, isCompleted: false));
                }
                catch (Exception error)
                {
                    FinishPumpWrite(callerToken, canceled: false);
                    slot.CompleteException(error);
                }
            }
        }
        finally
        {
            ReturnBuffer();
        }
    }

    private void EnsureWriteCapacity(int required)
    {
        if (_buffer is null)
        {
            _buffer = ArrayPool<byte>.Shared.Rent(Math.Max(DefaultBufferBytes, required));
            return;
        }

        if (_buffer.Length - _buffered >= required)
            return;

        var needed = checked(_buffered + required);
        var nextSize = Math.Max(needed, checked(_buffer.Length * 2));
        var next = ArrayPool<byte>.Shared.Rent(nextSize);
        if (_buffered > 0)
            _buffer.AsSpan(0, _buffered).CopyTo(next);
        ArrayPool<byte>.Shared.Return(_buffer);
        _buffer = next;
    }

    private bool TakeCancelRequested()
    {
        lock (_cancelGate)
        {
            if (!_cancelRequested)
                return false;
            _cancelRequested = false;
            return true;
        }
    }

    private bool TryPrepareCancellation(CancellationToken callerToken, out CancellationToken writeToken)
    {
        CancellationTokenRegistration oldRegistration = default;

        lock (_cancelGate)
        {
            if (_cancelRequested)
            {
                _cancelRequested = false;
                writeToken = default;
                return false;
            }

            // Fast path: steady-state reuse of the same caller token on an uncanceled CTS.
            if (_cancelCts is { IsCancellationRequested: false } activeCts &&
                callerToken == _registeredToken)
            {
                writeToken = activeCts.Token;
                return true;
            }

            if (callerToken != _registeredToken || _cancelCts is null || _cancelCts.IsCancellationRequested)
            {
                oldRegistration = _registeredTokenHandle;
                _registeredTokenHandle = default;
                _registeredToken = default;
            }
        }

        // Dispose any prior caller-token registration OUTSIDE _cancelGate so an in-flight
        // callback can finish before we check whether _cancelCts needs rotation.
        if (oldRegistration != default)
        {
            BeforeDisposeOldRegistrationForTests?.Invoke();
            oldRegistration.Dispose();
        }

        lock (_cancelGate)
        {
            if (_cancelRequested)
            {
                _cancelRequested = false;
                writeToken = default;
                return false;
            }

            if (_cancelCts is null || _cancelCts.IsCancellationRequested)
            {
                _cancelCts?.Dispose();
                _cancelCts = new CancellationTokenSource();
            }

            if (callerToken != _registeredToken)
            {
                _registeredToken = callerToken;
                _registeredTokenHandle = callerToken.CanBeCanceled
                    ? callerToken.UnsafeRegister(static state => TryCancel((CancellationTokenSource)state!), _cancelCts)
                    : default;
            }

            writeToken = _cancelCts.Token;
            return true;
        }
    }

    private async ValueTask<FlushResult> FlushFallbackAsync(
        ReadOnlyMemory<byte> payload,
        bool clearsBufferedOnSuccess,
        CancellationToken callerToken,
        CancellationToken writeToken)
    {
        try
        {
            await _stream.WriteAsync(payload, writeToken).ConfigureAwait(false);
            FinishSuccessfulWrite(clearsBufferedOnSuccess);
            FinishPumpWrite(callerToken, canceled: false);
            return new FlushResult(isCanceled: false, isCompleted: false);
        }
        catch (OperationCanceledException error)
        {
            TakeCancelRequested();
            FinishPumpWrite(callerToken, canceled: true);
            if (callerToken.IsCancellationRequested)
                throw new OperationCanceledException(error.Message, error, callerToken);
            return new FlushResult(isCanceled: true, isCompleted: false);
        }
        catch
        {
            FinishPumpWrite(callerToken, canceled: false);
            throw;
        }
    }

    private void FinishSuccessfulWrite(bool clearsBuffered)
    {
        if (clearsBuffered)
            _buffered = 0;
        // A direct write can follow GetMemory(largeHint) and Advance(0).
        ReleaseBufferIfOversized();
        // The stream may have finished successfully despite a concurrent cancellation.
        if (Volatile.Read(ref _cancelRequested))
            TakeCancelRequested();
    }

    private void ReleaseBufferIfOversized()
    {
        if (_buffered != 0)
            return;
        var buffer = Volatile.Read(ref _buffer);
        if (buffer is not null && buffer.Length > MaxRetainedBufferBytes &&
            ReferenceEquals(Interlocked.CompareExchange(ref _buffer, null, buffer), buffer))
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private void ReturnBuffer()
    {
        var buffer = Interlocked.Exchange(ref _buffer, null);
        if (buffer is not null)
            ArrayPool<byte>.Shared.Return(buffer);
        _buffered = 0;
    }

    private static void TryCancel(CancellationTokenSource cts)
    {
        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private sealed class FlushSlot : IValueTaskSource<FlushResult>
    {
        private ManualResetValueTaskSourceCore<FlushResult> _source;
        private int _owners;

        internal bool TryAcquire() => Interlocked.CompareExchange(ref _owners, 2, 0) == 0;

        internal ValueTask<FlushResult> Prepare()
        {
            _source.Reset();
            return new ValueTask<FlushResult>(this, _source.Version);
        }

        internal void CompleteResult(FlushResult result)
        {
            try { _source.SetResult(result); }
            finally { Interlocked.Decrement(ref _owners); }
        }

        internal void CompleteException(Exception error)
        {
            try { _source.SetException(error); }
            finally { Interlocked.Decrement(ref _owners); }
        }

        FlushResult IValueTaskSource<FlushResult>.GetResult(short token)
        {
            try { return _source.GetResult(token); }
            finally { Interlocked.Decrement(ref _owners); }
        }

        ValueTaskSourceStatus IValueTaskSource<FlushResult>.GetStatus(short token) => _source.GetStatus(token);

        void IValueTaskSource<FlushResult>.OnCompleted(
            Action<object?> continuation,
            object? state,
            short token,
            ValueTaskSourceOnCompletedFlags flags)
            => _source.OnCompleted(continuation, state, token, flags);
    }

    private sealed class InlineAsyncPulse : IValueTaskSource<bool>
    {
        private readonly Lock _gate = new();
        private ManualResetValueTaskSourceCore<bool> _source;
        private int _signalState;
        private int _waiterState;
        private int _completed;

        internal ValueTask<bool> WaitAsync()
        {
            if (Interlocked.Exchange(ref _signalState, 0) != 0)
                return ValueTask.FromResult(true);
            if (Volatile.Read(ref _completed) != 0)
                return ValueTask.FromResult(false);

            lock (_gate)
            {
                if (Interlocked.Exchange(ref _signalState, 0) != 0)
                    return ValueTask.FromResult(true);
                if (Volatile.Read(ref _completed) != 0)
                    return ValueTask.FromResult(false);
                _waiterState = 1;
                _source.Reset();
                return new ValueTask<bool>(this, _source.Version);
            }
        }

        internal void Pulse()
        {
            if (Volatile.Read(ref _completed) != 0)
                return;

            var wake = false;
            lock (_gate)
            {
                if (Volatile.Read(ref _completed) != 0)
                    return;
                if (_waiterState != 0)
                {
                    _waiterState = 0;
                    wake = true;
                }
                else
                {
                    Volatile.Write(ref _signalState, 1);
                }
            }

            if (wake)
                _source.SetResult(true);
        }

        internal void Complete()
        {
            if (Interlocked.Exchange(ref _completed, 1) != 0)
                return;

            var wake = false;
            lock (_gate)
            {
                if (_waiterState != 0)
                {
                    _waiterState = 0;
                    wake = true;
                }
                Volatile.Write(ref _signalState, 0);
            }

            if (wake)
                _source.SetResult(false);
        }

        bool IValueTaskSource<bool>.GetResult(short token) => _source.GetResult(token);
        ValueTaskSourceStatus IValueTaskSource<bool>.GetStatus(short token) => _source.GetStatus(token);
        void IValueTaskSource<bool>.OnCompleted(
            Action<object?> continuation,
            object? state,
            short token,
            ValueTaskSourceOnCompletedFlags flags)
            => _source.OnCompleted(continuation, state, token, flags);
    }
}
