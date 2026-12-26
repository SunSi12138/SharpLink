namespace SharpLink.Runtime;

/// <summary>Instance-scoped pool for packet writers.</summary>
public sealed class SharpLinkBufferWriterPool : IRpcBufferWriterPool, IDisposable
{
    private const int MaxShards = 8;
    private readonly RetainedShard[] _shards;
    private readonly int _shardMask;
    private readonly int _initialCapacity;
    private readonly int _maxPooledWriters;
    private readonly int _maxRetainedCapacityBytes;
    private int _disposed;

    /// <summary>Gets the minimum array capacity rented for each new writer lease.</summary>
    public int InitialCapacity => _initialCapacity;

    /// <summary>Creates a pool from a validated immutable option snapshot.</summary>
    /// <param name="options">Pool capacity and retention limits.</param>
    public SharpLinkBufferWriterPool(BufferWriterPoolOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var snapshot = options.CloneValidated();
        _initialCapacity = snapshot.InitialCapacity;
        _maxPooledWriters = snapshot.MaxPooledWriters;
        _maxRetainedCapacityBytes = snapshot.MaxRetainedCapacityBytes;

        var shardCount = SelectShardCount(_maxPooledWriters);
        _shardMask = shardCount - 1;
        _shards = new RetainedShard[shardCount];
        var baseCapacity = _maxPooledWriters / shardCount;
        var remainder = _maxPooledWriters - (baseCapacity * shardCount);
        for (var i = 0; i < shardCount; i++)
            _shards[i] = new RetainedShard(baseCapacity + (i < remainder ? 1 : 0));
    }

    /// <inheritdoc />
    public IRpcByteBufferWriter Rent()
        => RentCore(int.MaxValue, _initialCapacity);

    /// <inheritdoc />
    public IRpcByteBufferWriter Rent(int maxWrittenBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxWrittenBytes);
        return RentCore(maxWrittenBytes, Math.Min(_initialCapacity, maxWrittenBytes));
    }

    // A known-size frame only needs a small first slab; the negotiated write limit
    // remains unchanged so codecs may request scratch span larger than their output.
    internal IRpcByteBufferWriter RentForKnownFrame(int maxWrittenBytes, int expectedBytes)
        => RentCore(maxWrittenBytes, Math.Min(_initialCapacity, Math.Min(maxWrittenBytes, expectedBytes)));

    private IRpcByteBufferWriter RentCore(int maxWrittenBytes, int initialCapacity)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var home = Environment.CurrentManagedThreadId & _shardMask;
        var writer = TakeRetained(home) ?? PooledByteBufferWriter.CreateInactive();
        writer.Activate(initialCapacity, maxWrittenBytes);
        return writer;
    }

    /// <inheritdoc />
    public void Return(IRpcByteBufferWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        if (writer is not PooledByteBufferWriter pooledWriter)
        {
            writer.Dispose();
            return;
        }
        if (!pooledWriter.TryReturnToPool(_maxRetainedCapacityBytes))
            return;
        if (Volatile.Read(ref _disposed) != 0)
        {
            pooledWriter.ReleaseRetainedBuffer();
            return;
        }

        var home = Environment.CurrentManagedThreadId & _shardMask;
        var local = _shards[home];
        if (TryStoreFastSlot(local, pooledWriter))
            return;

        if (local.StackCapacity > 0)
        {
            var disposed = false;
            lock (local.Gate)
            {
                if (local.Disposed)
                {
                    disposed = true;
                }
                else if (local.Count < local.StackCapacity)
                {
                    local.PushUnderGate(pooledWriter);
                    return;
                }
            }

            if (disposed)
            {
                pooledWriter.ReleaseRetainedBuffer();
                return;
            }
        }

        for (var offset = 1; offset < _shards.Length; offset++)
        {
            var spare = _shards[(home + offset) & _shardMask];
            if (TryStoreFastSlot(spare, pooledWriter))
                return;
            if (spare.StackCapacity == 0 ||
                Volatile.Read(ref spare.Count) >= spare.StackCapacity ||
                !spare.Gate.TryEnter())
                continue;

            try
            {
                if (spare.Disposed)
                    break;
                if (spare.Count < spare.StackCapacity)
                {
                    spare.PushUnderGate(pooledWriter);
                    return;
                }
            }
            finally
            {
                spare.Gate.Exit();
            }
        }

        pooledWriter.ReleaseRetainedBuffer();
    }

    /// <summary>Releases every idle writer retained by this pool and rejects subsequent rents.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        foreach (var shard in _shards)
        {
            Interlocked.Exchange(ref shard.FastSlot, null)?.ReleaseRetainedBuffer();

            PooledByteBufferWriter?[]? items;
            int count;
            lock (shard.Gate)
            {
                shard.Disposed = true;
                items = shard.TakeAllUnderGate(out count);
            }

            if (items is null)
                continue;

            for (var i = 0; i < count; i++)
            {
                var writer = items[i];
                items[i] = null;
                writer?.ReleaseRetainedBuffer();
            }
        }
    }

    internal int RetainedCountForTests
    {
        get
        {
            var total = 0;
            foreach (var shard in _shards)
            {
                if (Volatile.Read(ref shard.FastSlot) is not null)
                    total++;
                lock (shard.Gate)
                    total += shard.Count;
            }
            return total;
        }
    }

    internal int CountRetainedCopiesForTests(IRpcByteBufferWriter writer)
    {
        var matches = 0;
        foreach (var shard in _shards)
        {
            if (ReferenceEquals(Volatile.Read(ref shard.FastSlot), writer))
                matches++;
            lock (shard.Gate)
                matches += shard.CountMatchesUnderGate(writer);
        }
        return matches;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryStoreFastSlot(RetainedShard shard, PooledByteBufferWriter writer)
    {
        if (Volatile.Read(ref shard.FastSlot) is not null ||
            Interlocked.CompareExchange(ref shard.FastSlot, writer, null) is not null)
            return false;

        // Full barrier above pairs with Dispose's Interlocked.Exchange(ref _disposed, 1):
        // either Dispose drains this slot or we observe _disposed != 0 and drain it here.
        if (Volatile.Read(ref _disposed) != 0)
            Interlocked.Exchange(ref shard.FastSlot, null)?.ReleaseRetainedBuffer();
        return true;
    }

    private PooledByteBufferWriter? TakeRetained(int home)
    {
        var local = _shards[home];
        if (Volatile.Read(ref local.FastSlot) is not null)
        {
            var fast = Interlocked.Exchange(ref local.FastSlot, null);
            if (fast is not null)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    fast.ReleaseRetainedBuffer();
                    ObjectDisposedException.ThrowIf(true, this);
                }
                return fast;
            }
        }

        if (local.StackCapacity > 0 && Volatile.Read(ref local.Count) != 0)
        {
            lock (local.Gate)
            {
                ObjectDisposedException.ThrowIf(local.Disposed, this);
                if (local.Count != 0)
                    return local.PopUnderGate();
            }
        }

        if (_shards.Length == 1)
            return null;

        var contended = 0;
        for (var offset = 1; offset < _shards.Length; offset++)
        {
            var index = (home + offset) & _shardMask;
            var donor = _shards[index];
            if (Volatile.Read(ref donor.FastSlot) is not null)
            {
                var fast = Interlocked.Exchange(ref donor.FastSlot, null);
                if (fast is not null)
                {
                    if (Volatile.Read(ref _disposed) != 0)
                    {
                        fast.ReleaseRetainedBuffer();
                        ObjectDisposedException.ThrowIf(true, this);
                    }
                    return fast;
                }
            }

            if (donor.StackCapacity == 0 || Volatile.Read(ref donor.Count) == 0)
                continue;
            if (!donor.Gate.TryEnter())
            {
                contended |= 1 << index;
                continue;
            }

            try
            {
                ObjectDisposedException.ThrowIf(donor.Disposed, this);
                if (donor.Count != 0)
                    return donor.PopUnderGate();
            }
            finally
            {
                donor.Gate.Exit();
            }
        }

        if (contended == 0)
            return null;

        for (var offset = 1; offset < _shards.Length; offset++)
        {
            var index = (home + offset) & _shardMask;
            if ((contended & (1 << index)) == 0)
                continue;
            var donor = _shards[index];
            lock (donor.Gate)
            {
                ObjectDisposedException.ThrowIf(donor.Disposed, this);
                if (donor.Count != 0)
                    return donor.PopUnderGate();
            }
        }

        return null;
    }

    private static int SelectShardCount(int maxPooledWriters)
    {
        var capped = Math.Min(MaxShards, maxPooledWriters);
        return 1 << BitOperations.Log2((uint)capped);
    }

    [StructLayout(LayoutKind.Explicit, Size = 64)]
    private struct CacheLinePad;

    private sealed class RetainedShard(int totalCapacity)
    {
        internal readonly CacheLinePad PadBefore = default;
        internal PooledByteBufferWriter? FastSlot;
        internal readonly Lock Gate = new();
        internal readonly int StackCapacity = totalCapacity - 1;
        internal int Count;
        internal bool Disposed;
        private PooledByteBufferWriter?[]? _items;
        internal readonly CacheLinePad PadAfter = default;

        internal PooledByteBufferWriter PopUnderGate()
        {
            var items = _items!;
            var index = --Count;
            var writer = items[index]!;
            items[index] = null;
            return writer;
        }

        internal void PushUnderGate(PooledByteBufferWriter writer)
        {
            var items = _items;
            if (items is null)
            {
                items = new PooledByteBufferWriter?[Math.Min(StackCapacity, 8)];
                _items = items;
            }
            else if (Count == items.Length)
            {
                var nextLength = Math.Min(StackCapacity, items.Length * 2);
                Array.Resize(ref items, nextLength);
                _items = items;
            }

            items[Count++] = writer;
        }

        internal PooledByteBufferWriter?[]? TakeAllUnderGate(out int count)
        {
            var items = _items;
            count = Count;
            _items = null;
            Count = 0;
            return items;
        }

        internal int CountMatchesUnderGate(IRpcByteBufferWriter target)
        {
            var items = _items;
            if (items is null)
                return 0;

            var matches = 0;
            for (var i = 0; i < Count; i++)
            {
                if (ReferenceEquals(items[i], target))
                    matches++;
            }
            return matches;
        }
    }
}
