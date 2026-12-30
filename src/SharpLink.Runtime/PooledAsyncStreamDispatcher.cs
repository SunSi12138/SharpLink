namespace SharpLink.Runtime;

/// <summary>Decodes a single-consumer RPC stream into a pooled asynchronous enumerator.</summary>
/// <typeparam name="T">The decoded stream item type.</typeparam>
/// <remarks>Dispose the enumerator to release buffered items and return the dispatcher to its pool.</remarks>
internal sealed partial class PooledAsyncStreamDispatcher<T> :
    IStreamConsumptionAwareDispatcher,
    IInboundStreamBuffer,
    IStreamDispatchLease,
    IStreamPhysicalLeaseOwner,
    IStreamLocalAbortDispatcher,
    IAsyncEnumerable<T>,
    IAsyncEnumerator<T>,
    IValueTaskSource<bool>
{
    private static readonly Lock PoolGate = new();
    private static PooledAsyncStreamDispatcher<T>? s_poolHead;
    private static int s_retainedCount;
    private PooledAsyncStreamDispatcher<T>? _poolNext;

    // 仅用于 WaitSource 的一致性（不是热路径锁）
    private readonly Lock _waitGate = new();

    // Only dispatch-state paths need serialization. The common no-state terminal path must stay
    // allocation-free and avoid this lock; it is the lifecycle measured by the pool benchmark.
    private readonly Lock _dispatchStateGate = new();

    private ManualResetValueTaskSourceCore<bool> _waitSource;

    // Growable SPSC segments avoid copying a ring while the consumer is reading it.
    private BufferSegment _firstSegment = new(16);
    private BufferSegment _consumerSegment;
    private BufferSegment _producerSegment;
    // Intrusive free stack: only the SPSC producer removes nodes while a lease is active.
    private BufferSegment? _freeSegments;
    private int _consumerIndex;
    private int _producerIndex;
    private int _totalCapacity = 16;
    // The producer reserves before publishing the slot. Only the consumer
    // advances the read count (including disposal after delivery has closed).
    // Their unsigned distance is bounded by MaxBufferedElements across wrap.
    private int _writingItem;
    private uint _reservedItems;
    private uint _consumedItems;

    // 0 = 无信号，1 = 有信号（WaitForData 的快路径）
    private int _signalState;

    // 0 = no waiter, 1 = registered/un-signaled, 2 = signaled but GetResult not consumed.
    // State 2 keeps the lease out of the pool while an asynchronously queued continuation still
    // owns the current ManualResetValueTaskSourceCore token.
    private int _waiterState;

    // 重要状态：用 Volatile 读写对称（审核 #3）
    private bool _completed;
    private bool _disposed;
    // Disposal completion is keyed by the disposing lease state. The final state is intentionally
    // retained across Reset so a delayed old-generation contender can identify that its disposal
    // already completed without observing fields from a later rental.
    private long _disposeFinalizedLeaseState;
    private DisposeCompletion? _disposeCompletion;
    private TerminalWaiters? _terminalWaiters;
    // Test hooks allocate storage only when a test installs a callback.
    private Action?[]? _testHooks;
    private int _terminalDispatchStateClosed;
    // 0 = no completion publisher, 1 = remote/local receive terminal publication still
    // owns the first dispatch-state close, 2 = its publication is complete.
    private int _terminalPublicationState;

    // GetAsyncEnumerator 原子防御（审核 #4）：0/1
    private int _enumeratorTaken;

    // The low two bits encode lease status; the remaining bits form a monotonic generation.
    // This lets a dispatch acquired while Active finish after Dispose transitions the same
    // generation to Disposing, while excluding stale work from a later rental.
    private long _leaseState;
    private int _producerOperations;
    private int _consumerOperations;
    private IStreamDispatchState? _dispatchState;
    private Exception? _error;

    private CancellationToken _enumerationToken;
    private CancellationTokenRegistration _enumerationCancellationRegistration;
    private CancellationToken _additionalEnumerationToken;
    private CancellationTokenRegistration _additionalEnumerationCancellationRegistration;

    private T? _current;
    private int _currentWord;
    private IRpcCodec<T>? _codec;
    private IDisposable? _physicalOwner;
    private bool _payloadNullable;
    private Action<long, ushort, int>? _bytesConsumed;
    private Action<long>? _consumerAbandoned;
    private Func<long, IStreamDispatchState?, ValueTask>? _consumerAbandonedAsync;
    private long _flowControlRequestId;
    private ushort _flowControlStreamId;
    private long _consumerAbandonedRequestId;
    private int _consumerTerminal;
    private Action<long, ushort, int>? _localAbortBytesConsumed;
    private long _localAbortRequestId;
    private ushort _localAbortStreamId;
    private long _localAbortRetentionLeaseState;
    private int _localAbortDeliveryState;
    private int _localAbortBufferRetired;

    private const int InitialCapacity = 16;
    private const int ShrinkThreshold = 256;
    private const int MaxBufferedElements = 4096;
    private const int MaxRetainedDispatchers = 1024;
    private const int ConsumerTerminalRemoteComplete = 1;
    private const int ConsumerTerminalAbandoned = 2;
    private const int ConsumerTerminalLocalAbort = 3;
    private const int ConsumerTerminalLocalReceiveFailure = 4;
    private const int LocalAbortClaimed = 0b01;
    private const int LocalAbortDelivery = 0b10;
    private const long LeaseStatusMask = 0b11L;
    private const long LeaseInactive = 0b00L;
    private const long LeaseActive = 0b01L;
    private const long LeaseDisposing = 0b10L;

    /// <inheritdoc />
    public ValueTask DispatchAsync(ReadOnlySequence<byte> payload)
        => DispatchAsync(payload, checked((int)payload.Length));

    /// <inheritdoc />
    public ValueTask DispatchAsync(ReadOnlySequence<byte> payload, int encodedByteCount)
    {
        if (!TryAcquireDispatch(out var leaseState))
            return RejectedDispatch();
        try
        {
            return DispatchAcquiredAsync(payload, encodedByteCount);
        }
        finally
        {
            ReleaseDispatch(leaseState);
        }
    }

    ValueTask IStreamDispatchLease.DispatchAcquiredAsync(
        ReadOnlySequence<byte> payload,
        int encodedByteCount)
        => DispatchAcquiredAsync(payload, encodedByteCount);

    private ValueTask DispatchAcquiredAsync(ReadOnlySequence<byte> payload, int encodedByteCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(encodedByteCount);
        // Wire ingress is serial per stream. A dispatch lease pins the rental
        // but does not exclude a second writer (including codec reentry).
        if (Interlocked.CompareExchange(ref _writingItem, 1, 0) != 0)
            return HandleOverlappingDispatch(payload, encodedByteCount);

        try { AppendItem(payload, encodedByteCount); }
        finally { Volatile.Write(ref _writingItem, 0); }
        return ValueTask.CompletedTask;
    }

    private ValueTask HandleOverlappingDispatch(ReadOnlySequence<byte> payload, int encodedByteCount)
    {
        try
        {
            if (!Volatile.Read(ref _completed) && !Volatile.Read(ref _disposed))
                throw new InvalidOperationException("Only one stream item can be written at a time.");

            // Producers that observed Active before disposal can still own a
            // retiring generation together. Preserve their decode and refund
            // contract, without allowing a second path to either SPSC cursor.
            _ = DecodeItem(payload);
            return ValueTask.CompletedTask;
        }
        finally { NotifyBytesConsumed(encodedByteCount); }
    }

    private T? DecodeItem(ReadOnlySequence<byte> payload)
    {
        var item = (_codec ?? throw new InvalidOperationException("Stream dispatcher has no codec."))
            .Deserialize(payload);
        if (!_payloadNullable && default(T) is null && item is null)
        {
            throw new SharpLinkException(
                SharpLinkErrorCode.DataLoss,
                "A non-nullable RPC stream item was null.");
        }
        return item;
    }

    private void AppendItem(ReadOnlySequence<byte> payload, int encodedByteCount)
    {
        T? item;
        try { item = DecodeItem(payload); }
        catch
        {
            NotifyBytesConsumed(encodedByteCount);
            throw;
        }

        // 生产者侧：如果已结束/已释放，直接丢弃（读用 Volatile 对称）
        if (Volatile.Read(ref _completed) || Volatile.Read(ref _disposed))
        {
            NotifyBytesConsumed(encodedByteCount);
            return;
        }

        var reserved = _reservedItems;
        if (unchecked(reserved - Volatile.Read(ref _consumedItems)) >= MaxBufferedElements)
        {
            CompleteLocalReceiveFailure(new SharpLinkException(
                SharpLinkErrorCode.ResourceExhausted,
                $"Stream receive buffer exceeded {MaxBufferedElements} elements."));
            NotifyBytesConsumed(encodedByteCount);
            return;
        }

        Volatile.Write(ref _reservedItems, unchecked(reserved + 1));
        Enqueue(item!, encodedByteCount);

        // 审核 #2：扩容路径不再内部 Signal，统一在外层一次
        Signal();
    }

    long IInboundStreamBuffer.Generation => CapturePhysicalLeaseGeneration();

    bool IInboundStreamBuffer.TryActivate(PreAdmissionStreamDispatcher stream, long generation)
    {
        // FinishAttach can race return and re-rent. Pin exactly the generation
        // observed at activation start before exposing any stream state to it.
        if (!TryAcquireObservedDispatch(generation))
            return false;
        try
        {
            lock (_dispatchStateGate)
            {
                if (Volatile.Read(ref _leaseState) != generation ||
                    Volatile.Read(ref _dispatchState) is not null)
                    return false;
                Volatile.Write(ref _dispatchState, stream);
                if (Volatile.Read(ref _completed) || Volatile.Read(ref _disposed))
                    CloseFirstTerminalDispatchState(stream);
                return true;
            }
        }
        finally { ReleaseDispatch(generation); }
    }

    ValueTask IInboundStreamBuffer.AppendAsync(ReadOnlySequence<byte> payload, int encodedByteCount)
        => DispatchAcquiredAsync(payload, encodedByteCount);

    void IInboundStreamBuffer.Retire(long generation)
    {
        // The dispatcher's own disposal may already have returned this buffer.
        // A late wake-up must never attempt to retire its next generation.
        TryReturnToPool(unchecked(generation + LeaseDisposing - LeaseActive));
    }

    void IStreamDispatchLease.BindDispatchState(IStreamDispatchState state)
    {
        if (!((IStreamDispatchLease)this).TryBindDispatchState(state))
            throw new InvalidOperationException("Stream dispatcher is already registered.");
    }

    bool IStreamDispatchLease.TryBindDispatchState(IStreamDispatchState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        lock (_dispatchStateGate)
        {
            if (Interlocked.CompareExchange(ref _dispatchState, state, null) is not null)
                return false;
            if (Volatile.Read(ref _completed) || Volatile.Read(ref _disposed))
                CloseFirstTerminalDispatchState(state);
            return true;
        }
    }

    void IStreamDispatchLease.OnDispatchesDrained() => TryReturnToPool();

    private static ValueTask RejectedDispatch()
    {
#if DEBUG
        return ValueTask.FromException(new ObjectDisposedException(
            typeof(PooledAsyncStreamDispatcher<T>).FullName,
            "A stream frame targeted a dispatcher after it was returned to the pool."));
#else
        return ValueTask.CompletedTask;
#endif
    }

    /// <inheritdoc />
    public void SetBytesConsumedCallback(
        Action<long, ushort, int>? callback,
        long requestId,
        ushort streamId)
    {
        _bytesConsumed = callback;
        _flowControlRequestId = requestId;
        _flowControlStreamId = streamId;
    }

    /// <summary>Registers a callback that cancels the remote request when the consumer abandons the stream.</summary>
    /// <param name="callback">The abandonment callback, or <see langword="null"/> to disable notification.</param>
    /// <param name="requestId">The request identifier passed to the callback.</param>
    public void SetConsumerAbandonedCallback(Action<long>? callback, long requestId)
    {
        _consumerAbandoned = callback;
        _consumerAbandonedAsync = null;
        _consumerAbandonedRequestId = requestId;
    }

    internal void SetConsumerAbandonedCallback(
        Func<long, IStreamDispatchState?, ValueTask>? callback,
        long requestId)
    {
        _consumerAbandoned = null;
        _consumerAbandonedAsync = callback;
        _consumerAbandonedRequestId = requestId;
    }

    /// <inheritdoc />
    public IAsyncEnumerator<T> GetAsyncEnumerator(CancellationToken cancellationToken = default)
    {
        // 审核 #4：原子防御，避免极端并发双进入
        if (Interlocked.CompareExchange(ref _enumeratorTaken, 1, 0) != 0)
            throw new InvalidOperationException("Only single consumer is supported.");

        if (cancellationToken.CanBeCanceled)
        {
            if (!_enumerationToken.CanBeCanceled)
                _enumerationToken = cancellationToken;
            else if (_enumerationToken != cancellationToken)
                _additionalEnumerationToken = cancellationToken;
        }

        _enumerationCancellationRegistration = _enumerationToken.CanBeCanceled
            ? _enumerationToken.UnsafeRegister(static state => ((PooledAsyncStreamDispatcher<T>)state!).Signal(), this)
            : default;
        _additionalEnumerationCancellationRegistration = _additionalEnumerationToken.CanBeCanceled
            ? _additionalEnumerationToken.UnsafeRegister(static state => ((PooledAsyncStreamDispatcher<T>)state!).Signal(), this)
            : default;

        return this;
    }

    // A small struct can have byte alignment (or several fields). Store its
    // bits in a naturally aligned word instead of assuming a volatile read
    // through a cast of the struct field would be atomic on every platform.
    private static bool UsesCurrentWord
        => Unsafe.SizeOf<T>() == sizeof(int) && !RuntimeHelpers.IsReferenceOrContainsReferences<T>();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void SetCurrent(T? value)
    {
        if (UsesCurrentWord)
            Volatile.Write(ref _currentWord, Unsafe.ReadUnaligned<int>(ref Unsafe.As<T?, byte>(ref value)));
        else
            _current = value;
    }

    /// <inheritdoc />
    public T Current
    {
        get
        {
            if (!UsesCurrentWord)
                return _current!;
            var bits = Volatile.Read(ref _currentWord);
            return Unsafe.As<int, T>(ref bits);
        }
    }

    /// <inheritdoc />
    public ValueTask<bool> MoveNextAsync()
    {
        try
        {
            var consumerLeaseState = Volatile.Read(ref _leaseState);
            if (GetLeaseStatus(consumerLeaseState) != LeaseActive)
            {
                return ValueTask.FromException<bool>(new ObjectDisposedException(
                    typeof(PooledAsyncStreamDispatcher<T>).FullName,
                    "The stream dispatcher lease is no longer active."));
            }

            ThrowIfEnumerationCanceled();

            // Synchronous fast path for pre-buffered reads. The outer async marker used to
            // charge every completion of this path with its state-machine builder overhead
            // even though the path completes synchronously and allocates nothing (issue #218).
            if (TryDequeue(out var value, out var encodedByteCount))
            {
                // Releasing delivery can wake disposal and return this rental.
                PublishDequeuedItem(value, encodedByteCount);
                return ValueTask.FromResult(true);
            }

            // Terminal path: completed with nothing left to drain finishes synchronously too.
            // Check the producer pins before sampling the final reservation:
            // a decode already in progress can finish during these checks.
            if (Volatile.Read(ref _completed) &&
                Volatile.Read(ref _producerOperations) == 0 &&
                Volatile.Read(ref _dispatchState)?.HasActiveDispatches != true && IsEmpty())
            {
                var err = _error;
                return err is not null
                    ? ReThrowAsync(err)
                    : ValueTask.FromResult(false);
            }

            return SlowMoveNextAsync(consumerLeaseState);
        }
        catch (Exception exception)
        {
            // The previous async signature captured any synchronous failure of this core into
            // the returned ValueTask. Preserve that observable contract instead of throwing
            // synchronously from a non-async method.
            return ReThrowAsync(exception);
        }
    }

    // Reproduces the completion semantics the previous async MoveNextAsync produced through
    // its method builder: OperationCanceledException completes the returned ValueTask as
    // canceled (IsCanceled/AsTask().IsCanceled), while any other exception faults it. The
    // completed await keeps this helper fully synchronous, matching an async method that
    // throws before its first suspension. Exceptional paths only — never the hot success path.
    private static async ValueTask<bool> ReThrowAsync(Exception exception)
    {
        await Task.CompletedTask.ConfigureAwait(false);
        throw exception;
    }

    // Only the pending single-consumer path needs a state machine. The dispatcher
    // lease is still released by the wait owner's finally before publishing completion.
    [AsyncMethodBuilder(typeof(CollectibleAwarePoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<bool> SlowMoveNextAsync(long consumerLeaseState)
    {
        var ownsConsumerOperation = false;
        try
        {
            while (true)
            {
                ThrowIfEnumerationCanceled();

                if (TryDequeue(out var value, out var encodedByteCount))
                {
                    // A suspended reader retries pool return in finally. Before the
                    // first suspension this lease can end as soon as delivery is released.
                    PublishDequeuedItem(value, encodedByteCount);
                    return true;
                }

                // 没取到：如果已完成则结束（并抛错误）
                if (Volatile.Read(ref _completed))
                {
                    if (Volatile.Read(ref _producerOperations) != 0 ||
                        Volatile.Read(ref _dispatchState)?.HasActiveDispatches == true || !IsEmpty())
                    {
                        EnsureSlowConsumerOperation(consumerLeaseState, ref ownsConsumerOperation);
                        await Task.Yield();
                        continue;
                    }

                    var err = _error;
                    if (err is not null)
                        throw err;

                    return false;
                }

                ThrowIfEnumerationCanceled();
                EnsureSlowConsumerOperation(consumerLeaseState, ref ownsConsumerOperation);
                await WaitForDataAsync().ConfigureAwait(false);
                InvokeTestHook(6);
            }
        }
        finally
        {
            if (ownsConsumerOperation)
                ReleaseReader();
        }
    }

    private void EnsureSlowConsumerOperation(long consumerLeaseState, ref bool ownsConsumerOperation)
    {
        if (ownsConsumerOperation)
            return;

        // A terminal yield still resumes to read this generation's buffer and error.
        InvokeTestHook(5);
        Interlocked.Increment(ref _consumerOperations);
        var currentLeaseState = Volatile.Read(ref _leaseState);
        if (!IsSameLeaseGeneration(currentLeaseState, consumerLeaseState) ||
            GetLeaseStatus(currentLeaseState) is not LeaseActive and not LeaseDisposing)
        {
            ReleaseReader();
            throw new ObjectDisposedException(
                typeof(PooledAsyncStreamDispatcher<T>).FullName,
                "The stream dispatcher was returned before its wait owner was acquired.");
        }
        ownsConsumerOperation = true;
    }

    /// <inheritdoc />
    public bool GetResult(short token) => ConsumeWaitResult(token);
    bool IValueTaskSource<bool>.GetResult(short token) => ConsumeWaitResult(token);

    /// <inheritdoc />
    public ValueTaskSourceStatus GetStatus(short token) => _waitSource.GetStatus(token);
    ValueTaskSourceStatus IValueTaskSource<bool>.GetStatus(short token) => _waitSource.GetStatus(token);

    /// <inheritdoc />
    public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        => _waitSource.OnCompleted(continuation, state, token, flags);

    void IValueTaskSource<bool>.OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        => _waitSource.OnCompleted(continuation, state, token, flags);

    private bool ConsumeWaitResult(short token)
    {
        var result = _waitSource.GetResult(token);
        if (Interlocked.CompareExchange(ref _waiterState, 0, 2) == 2)
        {
            // A real MoveNext continuation keeps its operation count until it has consumed
            // terminal/error/buffer state. Direct IValueTaskSource consumers have no such
            // outer operation and can retry return immediately.
            if (Volatile.Read(ref _consumerOperations) == 0)
                TryReturnToPool();
        }
        return result;
    }

    // --------------------------
    // Wait/Signal (async)
    // --------------------------

    internal PeerStreamReadProgress? PeerReadProgress { get; set; }

    private ValueTask<bool> WaitForDataAsync()
    {
        // 快路径：已有 signal
        if (Interlocked.Exchange(ref _signalState, 0) == 1)
            return ValueTask.FromResult(true);

        // A peer reader can be walking interleaved items for several streams.
        // Only the pinned consumer rechecks a latched signal. No notification
        // is deferred, and the lock below still closes the registration race.
        if (PeerReadProgress is { } progress && Volatile.Read(ref _consumedItems) != 0)
            progress.Recheck(ref _signalState);

        lock (_waitGate)
        {
            if (Interlocked.Exchange(ref _signalState, 0) == 1)
                return ValueTask.FromResult(true);

            // 单消费者下理论上不会重入，但保留防御
            if (Interlocked.CompareExchange(ref _waiterState, 1, 0) != 0)
                throw new InvalidOperationException("Only one waiter is supported.");

            if (Interlocked.Exchange(ref _signalState, 0) == 1)
            {
                Interlocked.Exchange(ref _waiterState, 0);
                return ValueTask.FromResult(true);
            }

            _waitSource.Reset();
            return new ValueTask<bool>(this, _waitSource.Version);
        }
    }

    private void Signal()
    {
        // 设置 signal（如果本来就有，则直接返回）
        if (Interlocked.Exchange(ref _signalState, 1) == 1)
            return;

        // 无 waiter：留给快路径
        if (Volatile.Read(ref _waiterState) == 0)
            return;

        lock (_waitGate)
        {
            if (Interlocked.CompareExchange(ref _waiterState, 2, 1) == 1)
            {
                Interlocked.Exchange(ref _signalState, 0);
                _waitSource.SetResult(true);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void NotifyBytesConsumed(int encodedByteCount)
    {
        if (_dispatchState is PreAdmissionStreamDispatcher stream)
            stream.NotifyBytesConsumed(encodedByteCount);
        else
            _bytesConsumed?.Invoke(_flowControlRequestId, _flowControlStreamId, encodedByteCount);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ThrowIfEnumerationCanceled()
    {
        _enumerationToken.ThrowIfCancellationRequested();
        if (_additionalEnumerationToken.CanBeCanceled)
            _additionalEnumerationToken.ThrowIfCancellationRequested();
    }
}
