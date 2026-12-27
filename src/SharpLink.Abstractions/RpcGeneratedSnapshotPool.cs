using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace SharpLink.Abstractions;

internal interface IRpcSnapshotPoolProvider
{
    RpcSnapshotPoolScope? SnapshotPools { get; }
}

// A manifest owns its list. Only the numeric budget is shared with other manifests,
// so a surviving context cannot keep a retired assembly alive through this graph.
internal sealed class RpcSnapshotPoolScope : IDisposable
{
    private sealed class Budget(int bytes)
    {
        internal int Remaining = bytes;
    }

    private readonly Budget _budget;
    private object? _head; // null, a pool, or this scope once closed

    internal RpcSnapshotPoolScope(int bytes) : this(new Budget(bytes)) { }
    private RpcSnapshotPoolScope(Budget budget) => _budget = budget;
    internal RpcSnapshotPoolScope CreateChild() => new(_budget);
    internal int Remaining => ReferenceEquals(Volatile.Read(ref _head), this)
        ? 0
        : Volatile.Read(ref _budget.Remaining);

    internal int Reserve(long slotBytes)
    {
        while (true)
        {
            var remaining = Remaining;
            var capacity = (int)Math.Min(8, (remaining - RpcGeneratedSnapshotPool.PoolBytes) / slotBytes);
            if (capacity <= 0)
                return 0;
            var after = remaining - (int)(RpcGeneratedSnapshotPool.PoolBytes + capacity * slotBytes);
            if (Interlocked.CompareExchange(ref _budget.Remaining, after, remaining) == remaining)
                return capacity;
        }
    }

    internal void Refund(int capacity, long slotBytes)
        => Interlocked.Add(ref _budget.Remaining, (int)(RpcGeneratedSnapshotPool.PoolBytes + capacity * slotBytes));

    internal bool Register(RpcGeneratedSnapshotPool pool)
    {
        while (true)
        {
            var head = Volatile.Read(ref _head);
            if (ReferenceEquals(head, this))
                return false;
            pool.Next = (RpcGeneratedSnapshotPool?)head;
            if (ReferenceEquals(Interlocked.CompareExchange(ref _head, pool, head), head))
                return true;
        }
    }

    public void Dispose()
    {
        var pool = Interlocked.Exchange(ref _head, this) as RpcGeneratedSnapshotPool;
        while (pool is not null)
        {
            var next = pool.Next;
            pool.Retire();
            pool = next;
        }
    }
}

/// <summary>Storage used by generated exact-size DTO codecs for cleared snapshots.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class RpcGeneratedSnapshotPool
{
    // Conservative managed accounting for the pool, its list link and array header.
    // Each slot additionally covers a reference, the shell header and aligned field storage.
    internal const int PoolBytes = 128;
    private readonly long _slotBytes;
    private readonly RpcSnapshotPoolScope _scope;
    internal RpcGeneratedSnapshotPool? Next;
    private IRpcSizedCodecSnapshot?[]? _slots;

    private RpcGeneratedSnapshotPool(RpcSnapshotPoolScope scope, int fieldBytes)
    {
        _scope = scope;
        _slotBytes = IntPtr.Size + 32 + ((fieldBytes + 15L) & ~15L);
    }

    /// <summary>Creates a codec-local handle when the provider supports snapshot retention.</summary>
    public static RpcGeneratedSnapshotPool? Create(IRpcCodecProvider provider, int fieldBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(fieldBytes);
        return provider is IRpcSnapshotPoolProvider { SnapshotPools: { } scope }
            ? new RpcGeneratedSnapshotPool(scope, fieldBytes)
            : null;
    }

    /// <summary>Detaches one cleared shell, or returns null on a miss.</summary>
    public IRpcSizedCodecSnapshot? TryRent()
    {
        var slots = Volatile.Read(ref _slots);
        if (slots is null)
            return null;
        for (var i = 0; i < slots.Length; i++)
        {
            if (Volatile.Read(ref slots[i]) is not null &&
                Interlocked.Exchange(ref slots[i], null) is { } snapshot)
                return snapshot;
        }
        return null;
    }

    /// <summary>Offers one cleared shell. Excess returns are dropped.</summary>
    public void Return(IRpcSizedCodecSnapshot snapshot)
    {
        var slots = Volatile.Read(ref _slots) ?? Activate();
        for (var i = 0; i < slots.Length; i++)
        {
            if (Volatile.Read(ref slots[i]) is null &&
                Interlocked.CompareExchange(ref slots[i], snapshot, null) is null)
                return;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private IRpcSizedCodecSnapshot?[] Activate()
    {
        // Only first use touches the shared counter. While activation is in progress,
        // concurrent returns may drop a shell instead of waiting for the allocator.
        var empty = Array.Empty<IRpcSizedCodecSnapshot?>();
        if (_scope.Remaining < PoolBytes + _slotBytes)
            return empty;
        if (Interlocked.CompareExchange(ref _slots, empty, null) is { } existing)
            return existing;

        var capacity = _scope.Reserve(_slotBytes);
        if (capacity == 0)
        {
            Volatile.Write(ref _slots, null);
            return empty;
        }
        IRpcSizedCodecSnapshot?[] slots;
        try
        {
            slots = new IRpcSizedCodecSnapshot?[capacity];
        }
        catch
        {
            _scope.Refund(capacity, _slotBytes);
            throw;
        }
        Volatile.Write(ref _slots, slots);
        if (_scope.Register(this))
            return slots;
        Retire();
        return empty;
    }

    internal void Retire()
    {
        // Late offers can only reach a detached array held by an in-flight caller.
        var slots = Interlocked.Exchange(ref _slots, Array.Empty<IRpcSizedCodecSnapshot?>())!;
        Next = null;
        _scope.Refund(slots.Length, _slotBytes);
    }
}
