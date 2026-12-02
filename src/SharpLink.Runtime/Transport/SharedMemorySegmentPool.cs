namespace SharpLink.Runtime;

/// <summary>
/// Bounded retention for already-released shared-memory segment objects.
/// Initialization, byte-buffer ownership and live segment links remain with callers.
/// </summary>
internal sealed class SharedMemorySegmentPool<T> where T : class
{
    private readonly T?[] _slots;
    private readonly int _mask;

    internal SharedMemorySegmentPool(int capacity)
    {
        if (capacity <= 0 || capacity > 256 || (capacity & (capacity - 1)) != 0)
            throw new ArgumentOutOfRangeException(nameof(capacity));
        _slots = new T?[capacity];
        _mask = capacity - 1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal T? TryRent()
    {
        var first = Environment.CurrentManagedThreadId & _mask;
        return Interlocked.Exchange(ref _slots[first], null) ?? TryRentOther(first);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private T? TryRentOther(int first)
    {
        // A different thread may have returned the last idle segment. Inspect every
        // other slot once; thread affinity is only a hint, never separate capacity.
        for (var offset = 1; offset < _slots.Length; offset++)
        {
            var index = (first + offset) & _mask;
            if (Volatile.Read(ref _slots[index]) is null)
                continue;
            var item = Interlocked.Exchange(ref _slots[index], null);
            if (item is not null)
                return item;
        }
        return null;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void Return(T item)
    {
        var first = Environment.CurrentManagedThreadId & _mask;
        if (Interlocked.CompareExchange(ref _slots[first], item, null) is not null)
            ReturnOther(item, first);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ReturnOther(T item, int first)
    {
        for (var offset = 1; offset < _slots.Length; offset++)
        {
            var index = (first + offset) & _mask;
            if (Volatile.Read(ref _slots[index]) is null &&
                Interlocked.CompareExchange(ref _slots[index], item, null) is null)
                return;
        }
        // This pass could not claim a slot; concurrent activity may leave space
        // after a slot was inspected. Drop the reference without a reservation/count,
        // a per-return node, or a per-thread retained owner.
    }
}
