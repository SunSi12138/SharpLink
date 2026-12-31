using System.ComponentModel;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace SharpLink.Abstractions.Generated;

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
    private Assembly? _ownerAssembly;
    private object? _head; // null, a pool, or this scope once closed

    internal RpcSnapshotPoolScope(int bytes) => _budget = new Budget(bytes);
    private RpcSnapshotPoolScope(Budget budget, Assembly? ownerAssembly)
    {
        _budget = budget;
        _ownerAssembly = ownerAssembly;
    }

    internal RpcSnapshotPoolScope CreateSibling() => new(_budget, null);

    internal RpcSnapshotPoolScope CreateChild(Assembly ownerAssembly) => new(_budget, ownerAssembly);

    // A public factory can be invoked with the root provider or an unrelated manifest.
    // Generated shells are non-generic. A collectible constructed type could depend
    // on another loader through its type arguments even when its assembly matches.
    internal bool CanRetain(Type shellType)
        => !shellType.IsCollectible ||
            (!shellType.IsConstructedGenericType &&
             ReferenceEquals(shellType.Assembly, Volatile.Read(ref _ownerAssembly)));

    internal int Remaining => ReferenceEquals(Volatile.Read(ref _head), this)
        ? 0
        : Volatile.Read(ref _budget.Remaining);

    internal int Reserve(long slotBytes)
    {
        while (true)
        {
            var remaining = Remaining;
            var capacity = (int)Math.Min(RpcGeneratedSnapshotPool.MaxSlots,
                (remaining - RpcGeneratedSnapshotPool.PoolBytes) / slotBytes);
            if (capacity <= 0)
                return 0;
            // The padded slot array stays resident even while its shells are borrowed.
            var after = remaining - RpcGeneratedSnapshotPool.PoolBytes - capacity * RpcGeneratedSnapshotPool.SlotBytes;
            if (Interlocked.CompareExchange(ref _budget.Remaining, after, remaining) == remaining)
                return capacity;
        }
    }

    internal bool TryRetain(int bytes)
    {
        while (true)
        {
            var remaining = Remaining;
            if (remaining < bytes) return false;
            if (Interlocked.CompareExchange(ref _budget.Remaining, remaining - bytes, remaining) == remaining)
                return true;
        }
    }

    internal void Refund(int bytes) => Interlocked.Add(ref _budget.Remaining, bytes);

    internal void RefundStorage(int capacity)
        => Refund(RpcGeneratedSnapshotPool.PoolBytes + capacity * RpcGeneratedSnapshotPool.SlotBytes);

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
        Volatile.Write(ref _ownerAssembly, null);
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
    // Keep each writable reference away from the array length and 64 bytes
    // from its neighbours. Account for the whole element, including padding.
    [StructLayout(LayoutKind.Explicit, Size = 64)]
    private struct Slot
    {
        [FieldOffset(56)] internal IRpcSizedCodecSnapshot? Value;
    }

    internal const int MaxSlots = 8;
    internal static int SlotBytes => Unsafe.SizeOf<Slot>();
    // Conservative managed accounting for the pool, list link and array header.
    internal const int PoolBytes = 128;
    private readonly long _slotBytes;
    private int ShellBytes => checked((int)(_slotBytes - SlotBytes));
    private readonly RpcSnapshotPoolScope _scope;
    internal RpcGeneratedSnapshotPool? Next;
    private Type? _shellType;
    private Slot[]? _slots;

    private RpcGeneratedSnapshotPool(RpcSnapshotPoolScope scope, int fieldBytes)
    {
        _scope = scope;
        _slotBytes = Unsafe.SizeOf<Slot>() + 32 + ((fieldBytes + 15L) & ~15L);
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
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public IRpcSizedCodecSnapshot? TryRent()
    {
        var slots = Volatile.Read(ref _slots);
        if (slots is not { Length: > 0 })
            return null;
        var home = Home(slots.Length);
        var rented = Interlocked.Exchange(ref slots[home].Value, null) ?? RentOther(slots, home);
        if (rented != null) _scope.Refund(ShellBytes);
        return rented;
    }

    /// <summary>
    /// Offers one cleared shell. Each pool accepts a single concrete type.
    /// Excess, mismatched and foreign collectible shells are dropped.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Return(IRpcSizedCodecSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var shellType = snapshot.GetType();
        var slots = Volatile.Read(ref _slots) ?? Activate(shellType);
        if (slots.Length == 0 || !ReferenceEquals(shellType, _shellType))
            return;
        if (!_scope.TryRetain(ShellBytes)) return;
        var home = Home(slots.Length);
        var stored = Interlocked.CompareExchange(ref slots[home].Value, snapshot, null) is null
            ? home : ReturnOther(slots, home, snapshot);
        // A retirement can detach the array between reading it and offering the
        // shell. Only the thread removing a non-null shell refunds its charge.
        if (stored < 0 || !ReferenceEquals(slots, Volatile.Read(ref _slots)) &&
            Interlocked.Exchange(ref slots[stored].Value, null) != null)
            _scope.Refund(ShellBytes);
    }

    // A preference, not ownership. Even with a partial budget, a collision or
    // a cross-thread hand-off, every slot remains reachable by every caller.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Home(int length)
    {
        var id = Environment.CurrentManagedThreadId;
        return length == MaxSlots ? id & (MaxSlots - 1) : id % length;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static IRpcSizedCodecSnapshot? RentOther(Slot[] slots, int home)
    {
        var i = home;
        for (var remaining = slots.Length - 1; remaining > 0; remaining--)
        {
            if (++i == slots.Length)
                i = 0;
            if (Volatile.Read(ref slots[i].Value) is not null &&
                Interlocked.Exchange(ref slots[i].Value, null) is { } snapshot)
                return snapshot;
        }
        return null;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ReturnOther(Slot[] slots, int home, IRpcSizedCodecSnapshot snapshot)
    {
        var i = home;
        for (var remaining = slots.Length - 1; remaining > 0; remaining--)
        {
            if (++i == slots.Length)
                i = 0;
            if (Volatile.Read(ref slots[i].Value) is null &&
                Interlocked.CompareExchange(ref slots[i].Value, snapshot, null) is null)
                return i;
        }
        return -1;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private Slot[] Activate(Type shellType)
    {
        // During first use concurrent returns may drop a shell instead of waiting
        // for the allocator. Registration isolates each owner's retirement list.
        var empty = Array.Empty<Slot>();
        if (_scope.Remaining < PoolBytes + _slotBytes || !_scope.CanRetain(shellType))
            return empty;
        if (Interlocked.CompareExchange(ref _slots, empty, null) is { } existing)
            return existing;

        var capacity = _scope.Reserve(_slotBytes);
        if (capacity == 0)
        {
            Volatile.Write(ref _slots, null);
            return empty;
        }
        Slot[] slots;
        try
        {
            slots = new Slot[capacity];
        }
        catch
        {
            _scope.RefundStorage(capacity);
            Volatile.Write(ref _slots, null);
            throw;
        }
        _shellType = shellType;
        Volatile.Write(ref _slots, slots);
        if (_scope.Register(this))
            return slots;
        Retire();
        return empty;
    }

    internal void Retire()
    {
        // Late offers can only reach a detached array held by an in-flight caller.
        var slots = Interlocked.Exchange(ref _slots, Array.Empty<Slot>())!;
        _shellType = null;
        Next = null;
        foreach (ref var slot in slots.AsSpan())
            if (Interlocked.Exchange(ref slot.Value, null) != null) _scope.Refund(ShellBytes);
        _scope.RefundStorage(slots.Length);
    }
}
