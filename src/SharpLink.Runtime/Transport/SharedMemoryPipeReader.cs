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
