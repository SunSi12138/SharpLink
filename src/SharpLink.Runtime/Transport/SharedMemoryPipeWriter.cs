namespace SharpLink.Runtime;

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
