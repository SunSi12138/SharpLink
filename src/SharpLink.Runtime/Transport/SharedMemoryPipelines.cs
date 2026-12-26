namespace SharpLink.Runtime;

internal sealed class SharedMemoryPipeReader : PipeReader
{
    private readonly SharedMemoryRingDirection _direction;
    private readonly SharedMemoryControlChannel _control;
    private readonly int _spinCount;
    private readonly RingSequenceSegment _firstSegment = new();
    private readonly RingSequenceSegment _secondSegment = new();
    private ReadOnlySequence<byte> _currentBuffer;
    private PooledReadBuffer? _staging;
    private long _readPosition;
    private long _cachedWritePosition;
    private int _currentRingLength;
    private bool _currentIsStaging;
    private bool _stagingExaminedAll;
    private bool _hasOutstandingRead;
    private TaskCompletionSource<bool>? _readActivityReleased;
    private int _peerWriterArmed;
    private int _cancelPending;
    // The read owns the mapping until AdvanceTo, including any intervening
    // close. Closing a live reader transfers final staging cleanup to it.
    private const int Reading = 1;
    private const int ClosingRead = 2;
    private int _readOperationPending;
    private TaskCompletionSource? _readerClosed;

    private bool IsCompleted => Volatile.Read(ref _readerClosed) is not null;

    internal bool HasPendingDataWait => !IsCompleted &&
        Volatile.Read(ref _cancelPending) == 0 && _control.HasPendingDataWait;

    public SharedMemoryPipeReader(
        SharedMemoryRingDirection direction,
        SharedMemoryControlChannel control,
        int spinCount)
    {
        _direction = direction;
        _control = control;
        _spinCount = spinCount;
        _readPosition = direction.ReadReadPosition();
        _cachedWritePosition = RefreshWritePosition();
    }

    public override void AdvanceTo(SequencePosition consumed)
        => AdvanceTo(consumed, consumed);

    public override void AdvanceTo(SequencePosition consumed, SequencePosition examined)
    {
        if (!Volatile.Read(ref _hasOutstandingRead))
            return;

        long consumedBytes;
        bool examinedAll;
        try
        {
            consumedBytes = _currentBuffer.Slice(0, consumed).Length;
            // Consuming a staging segment can clear or recycle the current sequence's start.
            examinedAll = _currentBuffer.Slice(0, examined).Length == _currentBuffer.Length;
        }
        catch (ArgumentOutOfRangeException exception)
        {
            throw new InvalidOperationException("Consumed and examined positions must belong to the active shared-memory read buffer.", exception);
        }

        if (IsCompleted)
        {
            // Connection disposal can race the consumer's finally/AdvanceTo. The mapping
            // may already be closing, so only release the locally staged buffer here.
            DisposeStaging();
        }
        else if (_currentIsStaging)
        {
            _staging!.Consume(checked((int)consumedBytes));
            _stagingExaminedAll = examinedAll && _staging.WrittenCount != 0;
            if (_staging.WrittenCount == 0)
                DisposeStaging();
        }
        else
        {
            var readPosition = _readPosition;
            var remaining = checked(_currentRingLength - (int)consumedBytes);
            // Pipe consumers are allowed to examine an incomplete frame without consuming it.
            // Move that examined tail out of the bounded ring so a frame larger than the ring,
            // or a frame crossing an arbitrary wrap boundary, can continue arriving.
            var shouldStage = remaining != 0 && examinedAll;
            if (shouldStage)
            {
                _staging = PooledReadBuffer.Rent(remaining);
                _staging.Append(_currentBuffer.Slice(consumed));
                _stagingExaminedAll = true;
                _readPosition = unchecked(readPosition + _currentRingLength);
                _direction.PublishReadPosition(_readPosition);
                if (_direction.TakeWriterWaiting() | TakePeerWriterArmed())
                    _control.SignalSpaceAvailable();
            }
            else
            {
                _readPosition = unchecked(readPosition + consumedBytes);
                _direction.PublishReadPosition(_readPosition);
                if (consumedBytes != 0 &&
                    (_direction.TakeWriterWaiting() | TakePeerWriterArmed()))
                    _control.SignalSpaceAvailable();
            }
        }
        _currentBuffer = default;
        _currentRingLength = 0;
        _currentIsStaging = false;
        Volatile.Write(ref _hasOutstandingRead, false);
        ReleaseRead();
    }

    public override void CancelPendingRead()
    {
        Volatile.Write(ref _cancelPending, 1);
        _control.PulseDataWaiter();
    }

    public override void Complete(Exception? exception = null)
    {
        if (IsCompleted)
            return;
        // Reject late reads immediately. A concurrent CompleteAsync must also
        // join this publisher before it can release the mapped reader flags.
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (Interlocked.CompareExchange(ref _readerClosed, closed, null) is not null)
            return;
        try
        {
            _direction.CloseReader();
            if (_direction.TakeWriterWaiting() | TakePeerWriterArmed())
                _control.SignalSpaceAvailable();
            _control.PulseDataWaiter();
            if (Interlocked.CompareExchange(ref _readOperationPending, ClosingRead, Reading) == 0)
                DisposeStaging();
        }
        finally
        {
            closed.SetResult();
        }
    }

    public override async ValueTask CompleteAsync(Exception? exception = null)
    {
        Complete(exception);
        await Volatile.Read(ref _readerClosed)!.Task.ConfigureAwait(false);
        await WaitForReadActivityReleaseAsync().ConfigureAwait(false);
        DisposeStaging();
    }

    public override bool TryRead(out ReadResult result)
    {
        BeginRead();
        try
        {
            if (Interlocked.Exchange(ref _cancelPending, 0) != 0)
            {
                result = new ReadResult(default, isCanceled: true, isCompleted: false);
                return true;
            }

            if (TryCreateAvailableReadResult(_stagingExaminedAll, out result))
                return true;
            result = default;
            return false;
        }
        finally
        {
            if (!_hasOutstandingRead)
                ReleaseRead();
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public override async ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
    {
        BeginRead();
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (Interlocked.Exchange(ref _cancelPending, 0) != 0)
                    return new ReadResult(default, isCanceled: true, isCompleted: false);
                if (TryCreateAvailableReadResult(_stagingExaminedAll, out var result))
                    return result;

                SpinBriefly();
                if (TryCreateAvailableReadResult(_stagingExaminedAll, out result))
                    return result;

                _direction.SetReaderWaiting();
                try
                {
                    if (TryCreateAvailableReadResult(_stagingExaminedAll, out result))
                        return result;
                    if (_control.IsClosed)
                        continue;

                    SharpLinkTelemetry.RecordSharedMemoryWait("reader");
                    using var registration = _control.ArmDataWait(cancellationToken);
                    // A control fault can wake us after the last write. Let
                    // the loop recheck cancellation and the final cursor.
                    _ = await _control.WaitForDataPulseAsync().ConfigureAwait(false);
                }
                finally
                {
                    _direction.ClearReaderWaiting();
                }
            }
        }
        finally
        {
            if (!_hasOutstandingRead)
                ReleaseRead();
        }
    }

    private int GetAvailableRingBytes(out bool completed)
    {
        var available = _direction.GetAvailableBytes(_cachedWritePosition, _readPosition);
        if (available != 0)
        {
            completed = false;
            return available;
        }

        // A writer publishes its last cursor before closing. Only a cursor
        // sampled after observing close can certify EOF for this read.
        completed = _direction.IsWriterClosed || _control.IsClosed;
        return _direction.GetAvailableBytes(RefreshWritePosition(), _readPosition);
    }

    private bool TryCreateReadResult(out ReadResult result)
    {
        var readPosition = _readPosition;
        var available = GetAvailableRingBytes(out var completed);
        if (available == 0)
        {
            if (completed)
            {
                _control.ThrowIfFaulted();
                result = new ReadResult(default, isCanceled: false, isCompleted: true);
                return true;
            }
            result = default;
            return false;
        }

        var index = (int)(unchecked((ulong)readPosition) & (uint)_direction.Mask);
        var firstLength = Math.Min(available, _direction.Capacity - index);
        if (firstLength == available)
        {
            _currentBuffer = new ReadOnlySequence<byte>(_direction.Memory.Slice(index, available));
        }
        else
        {
            _firstSegment.Reset(_direction.Memory.Slice(index, firstLength), 0);
            _secondSegment.Reset(_direction.Memory.Slice(0, available - firstLength), firstLength);
            _firstSegment.SetNext(_secondSegment);
            _currentBuffer = new ReadOnlySequence<byte>(
                _firstSegment,
                0,
                _secondSegment,
                _secondSegment.Memory.Length);
        }

        Volatile.Write(ref _hasOutstandingRead, true);
        _currentRingLength = available;
        _currentIsStaging = false;
        result = new ReadResult(_currentBuffer, isCanceled: false, isCompleted: false);
        return true;
    }

    private bool TryCreateAvailableReadResult(
        bool requireAdditionalStagingData,
        out ReadResult result)
    {
        // A close that saw no active read may recycle staging; check before borrowing it.
        if (IsCompleted)
        {
            result = new ReadResult(default, isCanceled: false, isCompleted: true);
            return true;
        }

        // Ring bytes continue any staged frame; never surface them as a standalone sequence.
        if (_staging is not null && _staging.WrittenCount != 0)
            return TryCreateStagedReadResult(requireAdditionalStagingData, out result);
        return TryCreateReadResult(out result);
    }

    private bool TryCreateStagedReadResult(bool requireAdditionalData, out ReadResult result)
    {
        if (_staging is null || _staging.WrittenCount == 0)
        {
            result = default;
            return false;
        }

        var appended = AppendAvailableRingToStaging(out var completed);
        if (completed && _control.IsFaulted)
        {
            // Deliver new or unexamined data first. Once the consumer needs
            // more input, report the fault instead of a successful EOF.
            if (requireAdditionalData && appended == 0)
                _control.ThrowIfFaulted();
            completed = false;
        }
        if (requireAdditionalData && appended == 0 && !completed)
        {
            result = default;
            return false;
        }

        _stagingExaminedAll = false;
        _currentBuffer = _staging.WrittenSequence;
        _currentIsStaging = true;
        _currentRingLength = 0;
        Volatile.Write(ref _hasOutstandingRead, true);
        result = new ReadResult(_currentBuffer, isCanceled: false, isCompleted: completed);
        return true;
    }

    private int AppendAvailableRingToStaging(out bool completed)
    {
        completed = false;
        if (_staging is null)
            return 0;
        var readPosition = _readPosition;
        var available = GetAvailableRingBytes(out completed);
        if (available == 0)
            return 0;

        if (_staging.WrittenCount > SharedMemoryTransportOptions.MaxCapacityPerDirectionBytes - available)
        {
            throw new SharpLinkException(
                SharpLinkErrorCode.ResourceExhausted,
                "Shared-memory fragmented read exceeded the maximum bounded staging size.");
        }

        var index = (int)(unchecked((ulong)readPosition) & (uint)_direction.Mask);
        var firstLength = Math.Min(available, _direction.Capacity - index);
        _staging.Append(_direction.Memory.Span.Slice(index, firstLength));
        if (firstLength != available)
            _staging.Append(_direction.Memory.Span[..(available - firstLength)]);
        _readPosition = unchecked(readPosition + available);
        _direction.PublishReadPosition(_readPosition);
        if (_direction.TakeWriterWaiting() | TakePeerWriterArmed())
            _control.SignalSpaceAvailable();
        return available;
    }

    internal void OnPeerWriterArmed()
    {
        if (IsCompleted)
            return;

        Interlocked.Exchange(ref _peerWriterArmed, 1);
        if (!_direction.IsWriterWaiting)
        {
            Interlocked.Exchange(ref _peerWriterArmed, 0);
            return;
        }
        // This callback runs on the control-channel reader, concurrently with the
        // pipe consumer. A pair of cursor snapshots can therefore be transiently
        // inconsistent. Only decide whether a wake might help here; the pipe hot
        // path performs the authoritative bounded-cursor validation.
        var writePosition = _direction.ReadWritePosition();
        var readPosition = _direction.ReadReadPosition();
        var available = unchecked((ulong)(writePosition - readPosition));
        if (available != (ulong)_direction.Capacity &&
            Interlocked.Exchange(ref _peerWriterArmed, 0) != 0)
        {
            _control.SignalSpaceAvailable();
        }
    }

    private bool TakePeerWriterArmed()
        => Interlocked.Exchange(ref _peerWriterArmed, 0) != 0;

    private void SpinBriefly() => SharedMemorySpin.Wait(_spinCount);

    private Task WaitForReadActivityReleaseAsync()
    {
        if (!HasReadActivity())
            return Task.CompletedTask;

        var created = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiter = Interlocked.CompareExchange(ref _readActivityReleased, created, null) ?? created;
        if (!HasReadActivity())
            waiter.TrySetResult(true);
        return waiter.Task;
    }

    private bool HasReadActivity() => Volatile.Read(ref _readOperationPending) != 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void BeginRead()
    {
        if (Interlocked.CompareExchange(ref _readOperationPending, Reading, 0) != 0)
            throw new InvalidOperationException(Volatile.Read(ref _hasOutstandingRead)
                ? "AdvanceTo must be called before reading again."
                : "Only one shared-memory read operation can be pending.");
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ReleaseRead()
    {
        // If close won the exchange, keep the lease through staging cleanup.
        // A late read during close may also be the first to detach staging.
        if (!IsCompleted && Interlocked.CompareExchange(ref _readOperationPending, 0, Reading) == Reading)
            return;
        ReleaseClosingRead();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ReleaseClosingRead()
    {
        try
        {
            DisposeStaging();
        }
        finally
        {
            // Pair with the waiter's publication and final activity check. A
            // release store alone can miss the waiter while it sees us active.
            Interlocked.Exchange(ref _readOperationPending, 0);
            Volatile.Read(ref _readActivityReleased)?.TrySetResult(true);
        }
    }

    private void DisposeStaging()
    {
        // Return the detached epoch only. Another reader can now rent its empty head.
        Interlocked.Exchange(ref _staging, null)?.Return();
        _stagingExaminedAll = false;
    }

    private long RefreshWritePosition()
    {
        SharpLinkTelemetry.RecordSharedMemoryCursorRefresh("reader_write");
        _cachedWritePosition = _direction.ReadWritePosition();
        return _cachedWritePosition;
    }

    private sealed class RingSequenceSegment : ReadOnlySequenceSegment<byte>
    {
        public void Reset(Memory<byte> memory, long runningIndex)
        {
            Memory = memory;
            RunningIndex = runningIndex;
            Next = null;
        }

        public void SetNext(RingSequenceSegment next) => Next = next;
    }

    // The epoch owner doubles as its initial sequence segment. Consuming that
    // segment returns its bytes immediately; only the empty owner stays attached.
    private sealed class PooledReadBuffer : StagingSegment
    {
        private const int MaxRetainedSegments = 256;
        private const int MaxRetainedHeads = 32;
        private static readonly SharedMemorySegmentPool<StagingSegment> SegmentPool = new(MaxRetainedSegments);
        private static readonly SharedMemorySegmentPool<PooledReadBuffer> HeadPool = new(MaxRetainedHeads);

        private int _minimumSegmentSize;
        private StagingSegment? _first;
        private StagingSegment? _last;
        private int _firstOffset;
        private int _writtenCount;
        private int _disposed;

        internal static PooledReadBuffer Rent(int prefixSize)
        {
            var head = HeadPool.TryRent() ?? new PooledReadBuffer();
            head._minimumSegmentSize = Math.Max(256, prefixSize);
            Volatile.Write(ref head._disposed, 0);
            return head;
        }

        public int WrittenCount => _writtenCount;

        public ReadOnlySequence<byte> WrittenSequence
            => _first is null
                ? ReadOnlySequence<byte>.Empty
                : new ReadOnlySequence<byte>(
                    _first,
                    _firstOffset,
                    _last!,
                    _last!.Memory.Length);

        public void Append(ReadOnlySequence<byte> sequence)
        {
            foreach (var segment in sequence)
                Append(segment.Span);
        }

        public void Append(ReadOnlySpan<byte> source)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            var remaining = source;
            while (!remaining.IsEmpty)
            {
                if (_last is null || _last.AvailableCapacity == 0)
                    AppendSegment(Math.Max(_minimumSegmentSize, remaining.Length));
                var copied = _last!.CopyFrom(remaining);
                _writtenCount = checked(_writtenCount + copied);
                remaining = remaining[copied..];
            }
            SharpLinkTelemetry.RecordSharedMemoryStagingBytes(source.Length);
        }

        public void Consume(int count)
        {
            if (count < 0 || count > WrittenCount)
                throw new ArgumentOutOfRangeException(nameof(count));
            _writtenCount -= count;
            while (count != 0)
            {
                var available = _first!.Memory.Length - _firstOffset;
                if (count < available)
                {
                    _firstOffset += count;
                    return;
                }

                count -= available;
                var consumed = _first;
                _first = consumed.NextSegment;
                consumed.SetNext(null);
                ReleaseStagingBlock(consumed);
                _firstOffset = 0;
            }

            if (_first is null)
                _last = null;
        }

        internal void Return()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            while (_first is not null)
            {
                var segment = _first;
                _first = segment.NextSegment;
                segment.SetNext(null);
                ReleaseStagingBlock(segment);
            }
            _last = null;
            _firstOffset = 0;
            _writtenCount = 0;
            HeadPool.Return(this);
        }

        private void AppendSegment(int capacity)
        {
            if (_last is null)
            {
                Initialize(capacity, runningIndex: 0);
                _first = _last = this;
                return;
            }

            var segment = RentSegment(capacity, checked(_last.RunningIndex + _last.Memory.Length));
            _last.SetNext(segment);
            _last = segment;
        }

        private static StagingSegment RentSegment(int capacity, long runningIndex)
        {
            var segment = SegmentPool.TryRent() ?? new StagingSegment();
            segment.Initialize(capacity, runningIndex);
            return segment;
        }

        private void ReleaseStagingBlock(StagingSegment segment)
        {
            if (ReferenceEquals(segment, this))
                Release();
            else
                ReturnSegment(segment);
        }

        private static void ReturnSegment(StagingSegment segment)
        {
            segment.Release();
            SegmentPool.Return(segment);
        }
    }

    private class StagingSegment : ReadOnlySequenceSegment<byte>
    {
        private byte[] _buffer = Array.Empty<byte>();
        private int _written;

        public int AvailableCapacity => _buffer.Length - _written;
        public StagingSegment? NextSegment => (StagingSegment?)Next;

        public void Initialize(int capacity, long runningIndex)
        {
            _buffer = ArrayPool<byte>.Shared.Rent(capacity);
            _written = 0;
            Memory = default;
            RunningIndex = runningIndex;
            Next = null;
        }

        public int CopyFrom(ReadOnlySpan<byte> source)
        {
            var count = Math.Min(source.Length, AvailableCapacity);
            source[..count].CopyTo(_buffer.AsSpan(_written));
            _written += count;
            Memory = _buffer.AsMemory(0, _written);
            return count;
        }

        public void SetNext(StagingSegment? next) => Next = next;

        public void Release()
        {
            var buffer = Interlocked.Exchange(ref _buffer, Array.Empty<byte>());
            if (buffer.Length != 0)
                ArrayPool<byte>.Shared.Return(buffer);
            _written = 0;
            Memory = default;
            RunningIndex = 0;
            Next = null;
        }
    }
}

internal sealed partial class SharedMemoryPipeWriter : PipeWriter
{
    private readonly SharedMemoryRingDirection _direction;
    private readonly SharedMemoryControlChannel _control;
    private readonly int _spinCount;
    private readonly SemaphoreSlim _flushGate = new(1, 1);
    private long _publishedWritePosition;
    private long _reservedWritePosition;
    private long _cachedReadPosition;
    private PooledSpillBuffer? _spill;
    // Retain the owner across spills; the idle owner holds no rented segments.
    private PooledSpillBuffer? _spillBuffer;
    private SpillReason _lastSpillReason;
    private int _lastMemoryLength;
    private BufferKind _lastBufferKind;
    private int _peerReaderArmed;
    private int _cancelPending;
    private TaskCompletionSource? _completion;

    private bool IsCompleted => Volatile.Read(ref _completion) is not null;

    public SharedMemoryPipeWriter(
        SharedMemoryRingDirection direction,
        SharedMemoryControlChannel control,
        int spinCount)
    {
        _direction = direction;
        _control = control;
        _spinCount = spinCount;
        _publishedWritePosition = direction.ReadWritePosition();
        _reservedWritePosition = _publishedWritePosition;
        _cachedReadPosition = RefreshReadPosition();
    }

    public override bool CanGetUnflushedBytes => true;

    public override long UnflushedBytes
        => unchecked(_reservedWritePosition - _publishedWritePosition) +
           (_spill?.WrittenCount ?? 0);

    public override void Advance(int bytes)
    {
        if (bytes < 0 || bytes > _lastMemoryLength)
            throw new ArgumentOutOfRangeException(nameof(bytes));
        if (_lastBufferKind == BufferKind.None)
            throw new InvalidOperationException("GetMemory or GetSpan must be called before Advance.");

        var direct = _lastBufferKind == BufferKind.Direct;
        if (direct)
            _reservedWritePosition = unchecked(_reservedWritePosition + bytes);
        else
            _spill!.Advance(bytes);

        // CompleteAsync invoked by a byte observer must see the committed write.
        _lastBufferKind = BufferKind.None;
        _lastMemoryLength = 0;
        if (direct)
            SharpLinkTelemetry.RecordSharedMemoryDirectWriteBytes(bytes);
        else
            SharpLinkTelemetry.RecordSharedMemorySpillBytes(bytes, GetSpillReasonName(_lastSpillReason));
    }

    public override Memory<byte> GetMemory(int sizeHint = 0)
    {
        ObjectDisposedException.ThrowIf(IsCompleted, this);
        if (_lastBufferKind != BufferKind.None)
            throw new InvalidOperationException("Advance must be called before requesting another buffer.");
        ArgumentOutOfRangeException.ThrowIfNegative(sizeHint);
        sizeHint = Math.Max(1, sizeHint);
        if (sizeHint > SharedMemoryTransportOptions.MaxCapacityPerDirectionBytes)
        {
            throw new SharpLinkException(
                SharpLinkErrorCode.ResourceExhausted,
                "Shared-memory spill requests cannot exceed the maximum per-direction capacity.");
        }

        var spillReason = SpillReason.Pending;
        Memory<byte> memory;
        if (_spill is null && TryGetDirectMemory(sizeHint, out memory, out spillReason))
        {
            _lastBufferKind = BufferKind.Direct;
            _lastMemoryLength = memory.Length;
            return memory;
        }

        if (_spill is null)
        {
            _spill = _spillBuffer ??= new PooledSpillBuffer();
            _lastSpillReason = spillReason;
        }
        else
        {
            _lastSpillReason = SpillReason.Pending;
        }
        memory = _spill.GetMemory(sizeHint);
        _lastBufferKind = BufferKind.Spill;
        _lastMemoryLength = memory.Length;
        return memory;
    }

    public override Span<byte> GetSpan(int sizeHint = 0) => GetMemory(sizeHint).Span;

    public override void CancelPendingFlush()
    {
        Volatile.Write(ref _cancelPending, 1);
        _control.PulseSpaceWaiter();
    }

    // The shared-memory writer's ValueTask is consumed once. A real spill can
    // suspend this outer frame even though the inner drain is already pooled.
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public override async ValueTask<FlushResult> FlushAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(IsCompleted, this);
        if (_lastBufferKind != BufferKind.None)
            throw new InvalidOperationException("Advance must be called before FlushAsync.");

        await _flushGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (IsCompleted)
                return new FlushResult(isCanceled: false, isCompleted: true);
            if (Interlocked.Exchange(ref _cancelPending, 0) != 0)
                return new FlushResult(isCanceled: true, isCompleted: false);
            if (_direction.IsReaderClosed || _control.IsClosed)
            {
                _control.ThrowIfFaulted();
                return new FlushResult(isCanceled: false, isCompleted: true);
            }

            PublishDirectWrites();
            if (_spill is not null && !await DrainSpillAsync(cancellationToken).ConfigureAwait(false))
            {
                var completed = IsCompleted;
                return new FlushResult(isCanceled: !completed, isCompleted: completed);
            }
            if (_direction.IsReaderClosed || _control.IsClosed)
            {
                _control.ThrowIfFaulted();
                return new FlushResult(isCanceled: false, isCompleted: true);
            }
            return new FlushResult(isCanceled: false, isCompleted: false);
        }
        finally
        {
            _flushGate.Release();
        }
    }

    private bool TryGetDirectMemory(
        int sizeHint,
        out Memory<byte> memory,
        out SpillReason spillReason)
    {
        var free = GetCachedFreeBytes(_reservedWritePosition, sizeHint, reserving: true);
        if (free < sizeHint)
        {
            memory = default;
            spillReason = SpillReason.Backpressure;
            return false;
        }

        var index = (int)(unchecked((ulong)_reservedWritePosition) & (uint)_direction.Mask);
        var contiguous = Math.Min(free, _direction.Capacity - index);
        if (contiguous < sizeHint)
        {
            memory = default;
            spillReason = SpillReason.Wrap;
            return false;
        }

        memory = _direction.Memory.Slice(index, contiguous);
        spillReason = default;
        return true;
    }

    private void PublishDirectWrites()
    {
        if (_reservedWritePosition == _publishedWritePosition)
            return;
        _publishedWritePosition = _reservedWritePosition;
        _direction.PublishWritePosition(_publishedWritePosition);
        if (_direction.TakeReaderWaiting() | TakePeerReaderArmed())
            _control.SignalDataAvailable();
    }

    // FlushAsync consumes this operation once while holding the writer's flush gate.
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<bool> DrainSpillAsync(CancellationToken cancellationToken)
    {
        while (_spill is not null && _spill.WrittenCount != 0)
        {
            if (IsCompleted)
                return false;
            cancellationToken.ThrowIfCancellationRequested();
            if (Interlocked.Exchange(ref _cancelPending, 0) != 0)
                return false;
            if (_direction.IsReaderClosed || _control.IsClosed)
            {
                _control.ThrowIfFaulted();
                throw new SharpLinkException(SharpLinkErrorCode.ConnectionClosed, "Shared-memory peer stopped reading.");
            }

            var free = GetCachedFreeBytes(_publishedWritePosition, minimumBytes: 1);
            var readPosition = _cachedReadPosition;
            if (free == 0)
            {
                SpinBriefly();
                readPosition = RefreshReadPosition();
                free = _direction.Capacity - _direction.GetAvailableBytes(_publishedWritePosition, readPosition);
            }
            if (free == 0)
            {
                _direction.SetWriterWaiting();
                readPosition = RefreshReadPosition();
                free = _direction.Capacity - _direction.GetAvailableBytes(_publishedWritePosition, readPosition);
                if (free == 0)
                {
                    try
                    {
                        if (_direction.IsReaderClosed || _control.IsClosed)
                        {
                            _control.ThrowIfFaulted();
                            throw new SharpLinkException(SharpLinkErrorCode.ConnectionClosed, "Shared-memory peer stopped reading.");
                        }
                        SharpLinkTelemetry.RecordSharedMemoryWait("writer");
                        using var registration = _control.ArmSpaceWait(cancellationToken);
                        _ = await _control.WaitForSpacePulseAsync().ConfigureAwait(false);
                        _control.CheckWait(cancellationToken);
                    }
                    finally
                    {
                        _direction.ClearWriterWaiting();
                    }
                    continue;
                }
                _direction.ClearWriterWaiting();
            }

            var index = (int)(unchecked((ulong)_publishedWritePosition) & (uint)_direction.Mask);
            var source = _spill.GetFirstWrittenMemory();
            var count = Math.Min(Math.Min(free, _direction.Capacity - index), source.Length);
            source.Span[..count].CopyTo(_direction.Memory.Span.Slice(index, count));
            _spill.ConsumeFirst(count);
            _publishedWritePosition = unchecked(_publishedWritePosition + count);
            _reservedWritePosition = _publishedWritePosition;
            _direction.PublishWritePosition(_publishedWritePosition);
            if (_direction.TakeReaderWaiting() | TakePeerReaderArmed())
                _control.SignalDataAvailable();
        }

        if (_spill is { } spill)
        {
            spill.ReleaseSegments();
            _spill = null;
        }
        return true;
    }

    internal void OnPeerReaderArmed()
    {
        if (IsCompleted)
            return;

        Interlocked.Exchange(ref _peerReaderArmed, 1);
        if (!_direction.IsReaderWaiting)
        {
            Interlocked.Exchange(ref _peerReaderArmed, 0);
            return;
        }
        // Read the peer-owned cursor first and the published cursor second. A
        // concurrent advance may produce a false-positive wake, which is safe;
        // it must not turn a notification hint into a connection-fatal layout
        // validation failure.
        var readPosition = _direction.ReadReadPosition();
        var writePosition = _direction.ReadWritePosition();
        if (writePosition != readPosition &&
            Interlocked.Exchange(ref _peerReaderArmed, 0) != 0)
        {
            _control.SignalDataAvailable();
        }
    }

    private bool TakePeerReaderArmed()
        => Interlocked.Exchange(ref _peerReaderArmed, 0) != 0;

    private void SpinBriefly() => SharedMemorySpin.Wait(_spinCount);

    private long RefreshReadPosition(bool reserving = false)
    {
        SharpLinkTelemetry.RecordSharedMemoryCursorRefresh("writer_read");
        // A reservation refresh runs outside the flush gate. Its listener may
        // have completed this writer and released the mapping in the meantime.
        if (reserving)
            ObjectDisposedException.ThrowIf(IsCompleted, this);
        _cachedReadPosition = _direction.ReadReadPosition();
        return _cachedReadPosition;
    }

    private int GetCachedFreeBytes(long writePosition, int minimumBytes, bool reserving = false)
    {
        var occupied = unchecked((ulong)(writePosition - _cachedReadPosition));
        if (occupied <= (ulong)_direction.Capacity)
        {
            var cachedFree = _direction.Capacity - (int)occupied;
            if (cachedFree >= minimumBytes)
                return cachedFree;
        }

        var readPosition = RefreshReadPosition(reserving);
        return _direction.Capacity - _direction.GetAvailableBytes(writePosition, readPosition);
    }

    private static string GetSpillReasonName(SpillReason reason)
        => reason switch
        {
            SpillReason.Wrap => "wrap",
            SpillReason.Backpressure => "backpressure",
            SpillReason.Pending => "pending",
            _ => "unknown"
        };

    private enum BufferKind
    {
        None,
        Direct,
        Spill
    }

    private enum SpillReason
    {
        None,
        Wrap,
        Backpressure,
        Pending
    }

    private sealed class PooledSpillBuffer : IDisposable
    {
        private const int MaxRetainedSegments = 256;
        private static readonly SharedMemorySegmentPool<SpillSegment> SegmentPool = new(MaxRetainedSegments);

        private SpillSegment? _first;
        private SpillSegment? _last;
        private int _firstOffset;
        private int _writtenCount;
        private int _disposed;

        public int WrittenCount => _writtenCount;

        // Called with bytes pending. A zero-byte Advance can leave an empty
        // reservation in front of a later, larger one.
        public ReadOnlyMemory<byte> GetFirstWrittenMemory()
        {
            while (_first!.WrittenCount == _firstOffset)
                ReleaseFirst();
            return _first.WrittenMemory[_firstOffset..];
        }

        public Memory<byte> GetMemory(int sizeHint)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (WrittenCount > SharedMemoryTransportOptions.MaxCapacityPerDirectionBytes - sizeHint)
            {
                throw new SharpLinkException(
                    SharpLinkErrorCode.ResourceExhausted,
                    "Shared-memory spill buffer exceeded the maximum per-direction capacity.");
            }
            if (_last is null || _last.AvailableCapacity < sizeHint)
                AppendSegment(Math.Max(256, sizeHint));
            return _last!.AvailableMemory;
        }

        public void Advance(int count)
        {
            if (_last is null || count < 0 || count > _last.AvailableCapacity)
                throw new ArgumentOutOfRangeException(nameof(count));
            if (WrittenCount > SharedMemoryTransportOptions.MaxCapacityPerDirectionBytes - count)
            {
                throw new SharpLinkException(
                    SharpLinkErrorCode.ResourceExhausted,
                    "Shared-memory spill buffer exceeded the maximum per-direction capacity.");
            }
            _last.Advance(count);
            _writtenCount = checked(_writtenCount + count);
        }

        public void ConsumeFirst(int count)
        {
            if ((uint)count > (uint)(_first!.WrittenCount - _firstOffset))
                throw new ArgumentOutOfRangeException(nameof(count));
            _writtenCount -= count;
            _firstOffset += count;
            if (_firstOffset == _first.WrittenCount)
                ReleaseFirst();
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                ReleaseSegments();
        }

        public void ReleaseSegments()
        {
            while (_first is not null)
                ReleaseFirst();
            _writtenCount = 0;
        }

        private void ReleaseFirst()
        {
            var first = _first!;
            _first = first.Next;
            if (_first is null)
                _last = null;
            first.Next = null;
            _firstOffset = 0;
            ReturnSegment(first);
        }

        private void AppendSegment(int capacity)
        {
            var segment = RentSegment(capacity);
            if (_last is null)
                _first = segment;
            else
                _last.Next = segment;
            _last = segment;
        }

        private static SpillSegment RentSegment(int capacity)
        {
            var segment = SegmentPool.TryRent() ?? new SpillSegment();
            segment.Initialize(capacity);
            return segment;
        }

        private static void ReturnSegment(SpillSegment segment)
        {
            segment.Release();
            SegmentPool.Return(segment);
        }

        private sealed class SpillSegment
        {
            private byte[] _buffer = Array.Empty<byte>();

            public int WrittenCount { get; private set; }
            public int AvailableCapacity => _buffer.Length - WrittenCount;
            public Memory<byte> AvailableMemory => _buffer.AsMemory(WrittenCount);
            public ReadOnlyMemory<byte> WrittenMemory => _buffer.AsMemory(0, WrittenCount);
            public SpillSegment? Next { get; set; }

            public void Initialize(int capacity)
            {
                _buffer = ArrayPool<byte>.Shared.Rent(capacity);
                WrittenCount = 0;
                Next = null;
            }

            public void Advance(int count) => WrittenCount += count;

            public void Release()
            {
                var buffer = Interlocked.Exchange(ref _buffer, Array.Empty<byte>());
                if (buffer.Length != 0)
                    ArrayPool<byte>.Shared.Return(buffer);
                WrittenCount = 0;
                Next = null;
            }
        }
    }
}
