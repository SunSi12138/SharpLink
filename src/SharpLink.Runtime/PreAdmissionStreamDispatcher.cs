namespace SharpLink.Runtime;

internal enum InboundStreamPhase : byte
{
    PreAdmitted,
    Active,
    Draining,
    Closed
}

/// <summary>
/// A single inbound route from pre-admission to closure. Raw retention, active
/// typed delivery, terminal publication and receive credit share this identity.
/// Only the typed storage is pooled. A closed consumer can still refund late
/// frames until the transport removes this route on peer EOF.
/// </summary>
internal sealed partial class PreAdmissionStreamDispatcher(
    SharpLinkBufferWriterPool buffers,
    Func<int, bool> reserveBytes,
    Action<int> releaseBytes,
    Action capacityExceeded,
    Func<ReadOnlySequence<byte>, PreAdmissionDecodedPayload>? decodeCompressed = null,
    bool retainUntilLocalCompletion = false,
    int maxRetainedBytes = int.MaxValue,
    StreamTerminalOwner retainedInputOwner = default)
    : StreamManager.DispatcherEntry, IStreamConsumptionAwareDispatcher, IStreamDispatchState
{
    private const int MaxBufferedElements = 4096;
    private static readonly Func<int, bool> UnboundedNoOpReserveBytes = static _ => true;
    private static readonly Action<int> UnboundedNoOpReleaseBytes = static _ => { };
    private static readonly Action UnboundedNoOpCapacityExceeded = static () => { };
    private static readonly RetentionPolicy UnboundedNoOpPolicy = new(
        UnboundedNoOpReserveBytes,
        UnboundedNoOpReleaseBytes,
        UnboundedNoOpCapacityExceeded,
        int.MaxValue);
    private static Action<long, ushort, bool>? s_bufferedItemObserverForTests;

    private readonly Lock _gate = new();
    private Queue<BufferedItem>? _items;
    private RetentionPolicy _retentionPolicy = CreateRetentionPolicy(
        reserveBytes,
        releaseBytes,
        capacityExceeded,
        maxRetainedBytes);
    private Func<ReadOnlySequence<byte>, PreAdmissionDecodedPayload>? _decodeCompressed = decodeCompressed;
    internal bool HasCompressedDecoder => Volatile.Read(ref _decodeCompressed) is not null;
    private IStreamDispatcher? _consumer;
    // EOF may arrive before a codec is available. Keep it as a FIFO marker
    // until activation consumes the raw prefix. Only then enter Draining.
    private InboundStreamPhase _phase;
    private long _bufferGeneration;
    private bool IsDrainingLocked => _phase is InboundStreamPhase.Draining or InboundStreamPhase.Closed;

    internal InboundStreamPhase Phase
    {
        get { lock (_gate) return _phase; }
    }

    private void BeginDrainLocked()
    {
        if (!IsDrainingLocked)
            _phase = InboundStreamPhase.Draining;
    }

    private Action<long, ushort, int>? _bytesConsumed;
    private long _requestId;
    private ushort _streamId;
    private Exception? _completion;
    private bool _completed;
    private bool _localAbandonRequested;
    private bool _retainUntilLocalCompletion = retainUntilLocalCompletion;
    private readonly StreamTerminalOwner _retainedInputOwner = retainUntilLocalCompletion ? retainedInputOwner : default;
    private bool _activating;
    private int _configurationVersion;
    private int _replayedDuringAttach;
    private int _retainedBytes;
    private int _activeConsumerOperations;
    private bool _retireRequested;
    private bool _retiring;
    private TaskCompletionSource? _operationsDrained;
    private TaskCompletionSource? _closedCompletion;

    internal static Action<long, ushort, bool>? BufferedItemObserverForTests
    {
        get => Volatile.Read(ref s_bufferedItemObserverForTests);
        set => Volatile.Write(ref s_bufferedItemObserverForTests, value);
    }

    internal int RetainedQueueCapacityForTests
    {
        get { lock (_gate) return _items?.EnsureCapacity(0) ?? 0; }
    }

    internal int RetainedBytesForTests
    {
        get
        {
            lock (_gate)
                return _retainedBytes;
        }
    }

    internal bool TryCompleteAndRetain(Exception? exception)
    {
        if (!TryBeginRetainedCompletion(exception, out var attached))
            return false;
        CompleteAttachedDispatcher(attached, exception);
        return true;
    }

    // A non-null child carries one completion dispatch. The caller releases the
    // parent route first and then forwards exactly once through CompleteAttachedDispatcher.
    internal bool TryBeginRetainedCompletion(Exception? exception, out IStreamDispatcher? attached)
    {
        attached = null;
        lock (_gate)
        {
            if (_localAbandonRequested ||
                (!_retainUntilLocalCompletion && (_phase != InboundStreamPhase.PreAdmitted || _activating)))
            {
                return false;
            }
            if (_completed)
                return true;

            _completed = true;
            _completion = exception;
            if (!_activating)
                _ = TryAcquireCompletionDispatchLocked(out attached);
        }

        return true;
    }

    internal void Abandon(out bool alreadyCompleted)
        => Abandon(out alreadyCompleted, admissionAlreadyClosed: false);

    private void Abandon(out bool alreadyCompleted, bool admissionAlreadyClosed)
    {
        Queue<BufferedItem>? discarded;
        TaskCompletionSource? dispatchesDrained = null;
        lock (_gate)
        {
            alreadyCompleted = _completed;
            if (_localAbandonRequested && !admissionAlreadyClosed)
                return;

            _localAbandonRequested = true;
            BeginDrainLocked();
            _retireRequested = true;
            discarded = TakeBufferedItemsLocked();
            if (_activeConsumerOperations == 0)
                dispatchesDrained = TakeDispatchesDrainedCompletionLocked();
        }

        DiscardAndFinalize(discarded, dispatchesDrained);
    }

    internal bool TryBeginAttach(IStreamDispatcher dispatcher, out bool alreadyCompleted)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        if (dispatcher is PreAdmissionStreamDispatcher)
        {
            alreadyCompleted = false;
            return true;
        }

        lock (_gate)
        {
            if (_phase != InboundStreamPhase.PreAdmitted || _activating || _retireRequested)
            {
                alreadyCompleted = false;
                return false;
            }

            _consumer = dispatcher;
            _bufferGeneration = dispatcher is IInboundStreamBuffer buffer ? buffer.Generation : 0;
            _activating = true;
            alreadyCompleted = _completed && !_retainUntilLocalCompletion;
            return true;
        }
    }

    internal void FinishAttach(IStreamDispatcher dispatcher)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        if (dispatcher is PreAdmissionStreamDispatcher reconfiguration)
        {
            // Reconfiguration may release buffered credit synchronously.
            ReconfigureFrom(reconfiguration);
            return;
        }

        lock (_gate)
        {
            if (!ReferenceEquals(_consumer, dispatcher) || !_activating)
                throw new InvalidOperationException("The generated stream dispatcher was not claimed for attachment.");
        }

        bool bound;
        try
        {
            if (dispatcher is IInboundStreamBuffer buffer)
                bound = buffer.TryActivate(this, _bufferGeneration);
            else
            {
                bound = dispatcher is not IStreamDispatchLease lease || lease.TryBindDispatchState(this);
                if (bound)
                    ConfigureAttachedDispatcher(dispatcher);
            }
        }
        catch (Exception exception)
        {
            FailAttachment(dispatcher, exception);
            throw;
        }

        if (!bound)
        {
            RollbackUnboundAttachment();
            throw new InvalidOperationException("Stream dispatcher is already registered.");
        }

        lock (_gate)
        {
            if (_phase == InboundStreamPhase.PreAdmitted)
                _phase = InboundStreamPhase.Active;
            if (_items is not { Count: > 0 } && !_completed && !_retireRequested && !IsDrainingLocked)
            {
                _activating = false;
                return;
            }
        }

        var replay = ReplayBufferedItemsAsync(dispatcher);
        if (replay.IsCompleted)
            replay.GetAwaiter().GetResult();
        else
            _ = ObserveReplayFailureAsync(replay);
    }

    public void Complete(bool isError, string? errorMessage)
        => Complete(isError
            ? new SharpLinkException(
                SharpLinkErrorCode.RemoteError,
                string.IsNullOrWhiteSpace(errorMessage) ? "Remote Error" : errorMessage)
            : null);

    public void Complete(Exception? exception)
    {
        IStreamDispatcher? attached = null;
        lock (_gate)
        {
            if (_completed)
                return;
            _completed = true;
            _completion = exception;
            if (!_activating)
                _ = TryAcquireCompletionDispatchLocked(out attached);
        }

        CompleteAttachedDispatcher(attached, exception);
    }

    public void SetBytesConsumedCallback(
        Action<long, ushort, int>? callback,
        long requestId,
        ushort streamId)
    {
        IStreamConsumptionAwareDispatcher? consumptionAware = null;
        lock (_gate)
        {
            _bytesConsumed = callback;
            _requestId = requestId;
            _streamId = streamId;
            _configurationVersion++;
            if (!_activating && _phase == InboundStreamPhase.Active &&
                _consumer is IStreamConsumptionAwareDispatcher child && child is not IInboundStreamBuffer)
            {
                _activeConsumerOperations++;
                consumptionAware = child;
            }
        }

        if (consumptionAware is null)
            return;
        try
        {
            consumptionAware.SetBytesConsumedCallback(callback, requestId, streamId);
        }
        finally { ReleaseConsumerOperation(); }
    }

    // The registry pins wire ingress. The consumer view below also includes
    // replay and terminal publication, which can outlive the request lookup.
    private int _routeId = -1;
    internal override bool IsSecondInput => _routeId == 2;
    internal override StreamManager.DispatcherEntry? First { get; set; }

    internal void BindRoute(ushort streamId)
    {
        if (Interlocked.CompareExchange(ref _routeId, streamId, -1) != -1)
            throw new InvalidOperationException("Stream dispatcher is already registered.");
    }

    internal void OnRouteDrained()
    {
        Queue<BufferedItem>? discarded = null;
        lock (_gate)
        {
            _retireRequested = true;
            if (!_activating)
                discarded = TakeBufferedItemsLocked();
        }

        DiscardAndFinalize(discarded);
    }

    bool IStreamDispatchState.HasActiveDispatches
    {
        get
        {
            lock (_gate)
                return _activeConsumerOperations != 0;
        }
    }

    bool IStreamDispatchState.IsDetached
    {
        get
        {
            lock (_gate)
                return _phase == InboundStreamPhase.Closed;
        }
    }

    ValueTask IStreamDispatchState.WaitForDispatchesDrainedAsync()
    {
        lock (_gate)
        {
            if (_activeConsumerOperations == 0)
                return ValueTask.CompletedTask;
            _operationsDrained ??= new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            return new ValueTask(_operationsDrained.Task);
        }
    }

    ValueTask IStreamDispatchState.WaitForDetachedAsync(CancellationToken cancellationToken)
    {
        Task task;
        lock (_gate)
        {
            if (_phase == InboundStreamPhase.Closed)
                return ValueTask.CompletedTask;
            _closedCompletion ??= new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            task = _closedCompletion.Task;
        }
        return cancellationToken.CanBeCanceled
            ? new ValueTask(task.WaitAsync(cancellationToken))
            : new ValueTask(task);
    }

    void IStreamDispatchState.Close()
    {
        Queue<BufferedItem>? discarded;
        TaskCompletionSource? dispatchesDrained = null;
        lock (_gate)
        {
            if (IsDrainingLocked)
                return;
            BeginDrainLocked();
            discarded = TakeBufferedItemsLocked();
            if (_activeConsumerOperations == 0)
                dispatchesDrained = TakeDispatchesDrainedCompletionLocked();
        }

        DiscardAndFinalize(discarded, dispatchesDrained);
    }

    private void ReconfigureFrom(PreAdmissionStreamDispatcher replacement)
    {
        RetentionPolicy replacementPolicy;
        Func<ReadOnlySequence<byte>, PreAdmissionDecodedPayload>? replacementDecoder;
        bool replacementRetainUntilLocalCompletion;
        lock (replacement._gate)
        {
            replacementPolicy = replacement._retentionPolicy;
            replacementDecoder = replacement._decodeCompressed;
            replacementRetainUntilLocalCompletion = replacement._retainUntilLocalCompletion;
        }

        Queue<BufferedItem>? rejected = null;
        lock (_gate)
        {
            _retentionPolicy = replacementPolicy;
            // Policy-only reconfiguration must leave already buffered raw frames decodable.
            if (replacementDecoder is not null)
                Volatile.Write(ref _decodeCompressed, replacementDecoder);
            _retainUntilLocalCompletion |= replacementRetainUntilLocalCompletion;
            _configurationVersion++;
            // Peer EOF closes ingress, but its buffered prefix still has to fit
            // the active mailbox. Discard an oversized prefix before replay,
            // preserving any earlier failure and never reopening a drained route.
            if (_retainedBytes > replacementPolicy.MaxRetainedBytes && !IsDrainingLocked)
            {
                _completed = true;
                _completion ??= CreateRetentionReconfigurationCapacityException(
                    replacementPolicy.MaxRetainedBytes);
                rejected = TakeBufferedItemsLocked();
            }
        }

        DiscardBufferedItems(rejected);
    }

    private bool CanRetainLocked(RetentionPolicy policy, int retainedBytes)
        => retainedBytes <= policy.MaxRetainedBytes - _retainedBytes;

    private Queue<BufferedItem>? TakeBufferedItemsLocked()
    {
        // Detach the backing array with its items. Cleanup owns the queue
        // exclusively and can invoke refunds outside the route gate.
        var items = _items;
        _items = null;
        return items;
    }

    private TaskCompletionSource? TakeDispatchesDrainedCompletionLocked()
    {
        var completion = _operationsDrained;
        _operationsDrained = null;
        return completion;
    }

    private void ReleaseBufferedItem(BufferedItem item, bool notifyBytesConsumed)
    {
        buffers.Return(item.Owner);
        lock (_gate)
        {
            _retainedBytes -= item.RetainedBytes;
            if (_retainedBytes < 0)
            {
                _retainedBytes += item.RetainedBytes;
                throw new InvalidOperationException("Inbound stream mailbox retained-byte count underflowed.");
            }
        }
        try { item.ReleaseBytes(item.RetainedBytes); }
        finally
        {
            if (notifyBytesConsumed)
                NotifyBytesConsumed(item.EncodedByteCount);
        }
    }

    internal static PreAdmissionStreamDispatcher CreateUnbounded(
        SharpLinkBufferWriterPool buffers,
        Func<ReadOnlySequence<byte>, PreAdmissionDecodedPayload>? decodeCompressed = null,
        bool retainUntilLocalCompletion = false,
        StreamTerminalOwner retainedInputOwner = default)
        => new(
            buffers,
            UnboundedNoOpReserveBytes,
            UnboundedNoOpReleaseBytes,
            UnboundedNoOpCapacityExceeded,
            decodeCompressed,
            retainUntilLocalCompletion,
            int.MaxValue,
            retainedInputOwner);

    private static RetentionPolicy CreateRetentionPolicy(
        Func<int, bool> reserveBytes,
        Action<int> releaseBytes,
        Action capacityExceeded,
        int maxRetainedBytes)
    {
        ArgumentNullException.ThrowIfNull(reserveBytes);
        ArgumentNullException.ThrowIfNull(releaseBytes);
        ArgumentNullException.ThrowIfNull(capacityExceeded);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxRetainedBytes);
        if (maxRetainedBytes == int.MaxValue &&
            ReferenceEquals(reserveBytes, UnboundedNoOpReserveBytes) &&
            ReferenceEquals(releaseBytes, UnboundedNoOpReleaseBytes) &&
            ReferenceEquals(capacityExceeded, UnboundedNoOpCapacityExceeded))
        {
            return UnboundedNoOpPolicy;
        }
        return new RetentionPolicy(reserveBytes, releaseBytes, capacityExceeded, maxRetainedBytes);
    }

    private static SharpLinkException CreateElementCapacityException()
        => new(
            SharpLinkErrorCode.ResourceExhausted,
            $"Stream receive buffer exceeded {MaxBufferedElements} elements.");

    private static SharpLinkException CreateRetentionCapacityException(int maxRetainedBytes)
        => new(
            SharpLinkErrorCode.ResourceExhausted,
            $"Deferred stream retention exceeded the stable {maxRetainedBytes}-byte mailbox budget.");

    private static SharpLinkException CreateRetentionReconfigurationCapacityException(int maxRetainedBytes)
        => new(
            SharpLinkErrorCode.ResourceExhausted,
            $"Existing deferred stream retention exceeds the active {maxRetainedBytes}-byte mailbox budget.");

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void NotifyBytesConsumed(int encodedByteCount)
        => _bytesConsumed?.Invoke(_requestId, _streamId, encodedByteCount);

    private sealed record RetentionPolicy(
        Func<int, bool> ReserveBytes,
        Action<int> ReleaseBytes,
        Action CapacityExceeded,
        int MaxRetainedBytes);

    private readonly record struct BufferedItem(
        IRpcByteBufferWriter Owner,
        int RetainedBytes,
        int EncodedByteCount,
        Action<int> ReleaseBytes,
        bool IsCompressed = false);
}

internal readonly record struct PreAdmissionDecodedPayload(
    ReadOnlySequence<byte> Payload,
    IRpcByteBufferWriter Owner,
    SharpLinkBufferWriterPool Pool) : IDisposable
{
    public void Dispose() => Pool.Return(Owner);
}
