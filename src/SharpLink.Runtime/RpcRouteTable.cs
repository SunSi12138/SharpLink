using System.Runtime.CompilerServices;

namespace SharpLink.Runtime;

/// <summary>
/// Paged O(1) session-local generational route table keyed by 8-byte <see cref="RpcRouteId"/>
/// (<c>[40-bit generation | 24-bit slotIndex]</c>), supporting dual-generation coexistence,
/// zero-downtime draining, protocol-level ABA protection on slot reuse, and complete strong-reference
/// release for collectible <see cref="System.Runtime.Loader.AssemblyLoadContext"/> unloading.
/// </summary>
internal sealed class RpcRouteTable<TTarget>
    where TTarget : class
{
    private const int PageShift = 6;
    private const int PageSize = 1 << PageShift;
    private const int PageMask = PageSize - 1;

    private readonly Lock _gate = new();
    private readonly uint _maxSlots;
    private readonly Stack<uint> _freeSlots = new();
    private Slot[]?[] _pages;
    private uint _nextFreshSlot = 1; // Slot 0 is reserved invalid.
    private ulong _nextGeneration = 1; // Generation 0 is reserved invalid.
    private int _activeRoutes;

    internal sealed class Slot
    {
        public ulong Generation;
        public TTarget? Target;
        public int Draining;
        public int ActiveCalls;
    }

    internal readonly struct DispatchLease : IDisposable
    {
        private readonly Slot? _slot;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal DispatchLease(Slot slot) => _slot = slot;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Dispose()
        {
            if (_slot is not null)
                Interlocked.Decrement(ref _slot.ActiveCalls);
        }
    }

    public RpcRouteTable(uint maxSlots = 65_536)
    {
        if (maxSlots == 0 || maxSlots > RpcRouteId.MaxSlotIndex)
            throw new ArgumentOutOfRangeException(nameof(maxSlots));
        _maxSlots = maxSlots;
        var pageCount = (int)(((ulong)maxSlots + PageSize) >> PageShift);
        _pages = new Slot[]?[Math.Max(1, pageCount)];
    }

    public int ActiveRouteCount => Volatile.Read(ref _activeRoutes);

    /// <summary>
    /// Allocates a fresh <see cref="RpcRouteId"/> for <paramref name="target"/> without freezing
    /// or disturbing existing routes (supporting same-session dual-generation coexistence).
    /// </summary>
    public RpcRouteId Allocate(TTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        lock (_gate)
        {
            uint slotIndex;
            if (_freeSlots.Count > 0)
            {
                slotIndex = _freeSlots.Pop();
            }
            else
            {
                if (_nextFreshSlot > _maxSlots)
                    throw new InvalidOperationException("Session route table capacity exhausted.");
                slotIndex = _nextFreshSlot++;
            }

            if (_nextGeneration > RpcRouteId.MaxGeneration)
                throw new InvalidOperationException("Session route generation space exhausted.");

            var generation = _nextGeneration++;
            var slot = GetOrCreateSlotLocked(slotIndex);
            Volatile.Write(ref slot.Target, target);
            Volatile.Write(ref slot.Draining, 0);
            Volatile.Write(ref slot.Generation, generation);
            Interlocked.Increment(ref _activeRoutes);
            return RpcRouteId.Pack(slotIndex, generation);
        }
    }

    /// <summary>
    /// O(1) hot-path dispatch entry with protocol-level generation ABA guard and active-call tracking.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryEnterDispatch(RpcRouteId routeId, out TTarget? target, out DispatchLease lease)
    {
        var slotIndex = routeId.SlotIndex;
        var expectedGen = routeId.Generation;
        if (slotIndex == 0 || expectedGen == 0)
        {
            target = null;
            lease = default;
            return false;
        }

        var pageIndex = (int)(slotIndex >> PageShift);
        var pages = Volatile.Read(ref _pages);
        if ((uint)pageIndex >= (uint)pages.Length)
        {
            target = null;
            lease = default;
            return false;
        }

        var page = Volatile.Read(ref pages[pageIndex]);
        if (page is null)
        {
            target = null;
            lease = default;
            return false;
        }

        var slot = Volatile.Read(ref page[slotIndex & PageMask]);
        if (slot is null || Volatile.Read(ref slot.Generation) != expectedGen || Volatile.Read(ref slot.Draining) != 0)
        {
            target = null;
            lease = default;
            return false;
        }

        Interlocked.Increment(ref slot.ActiveCalls);
        if (Volatile.Read(ref slot.Generation) == expectedGen &&
            Volatile.Read(ref slot.Draining) == 0 &&
            Volatile.Read(ref slot.Target) is { } resolved)
        {
            target = resolved;
            lease = new DispatchLease(slot);
            return true;
        }

        Interlocked.Decrement(ref slot.ActiveCalls);
        target = null;
        lease = default;
        return false;
    }

    /// <summary>Marks a route as draining so no new calls enter while in-flight calls finish.</summary>
    public bool BeginDrain(RpcRouteId routeId)
    {
        lock (_gate)
        {
            var slot = TryGetSlotLocked(routeId);
            if (slot is null)
                return false;
            Volatile.Write(ref slot.Draining, 1);
            return true;
        }
    }

    /// <summary>Gets the number of currently executing calls on the given route handle.</summary>
    public int GetActiveCallCount(RpcRouteId routeId)
    {
        lock (_gate)
        {
            var slot = TryGetSlotLocked(routeId);
            return slot is null ? 0 : Volatile.Read(ref slot.ActiveCalls);
        }
    }

    /// <summary>
    /// Releases a drained route slot when no calls remain active, clearing all strong references
    /// to <typeparamref name="TTarget"/> and returning the slot index to the free-list for safe reuse.
    /// </summary>
    public bool TryRelease(RpcRouteId routeId)
    {
        lock (_gate)
        {
            var slot = TryGetSlotLocked(routeId);
            if (slot is null)
                return false;

            Interlocked.Exchange(ref slot.Draining, 1);
            if (Volatile.Read(ref slot.ActiveCalls) != 0)
                return false;

            Interlocked.Exchange(ref slot.Generation, 0);
            Volatile.Write(ref slot.Target, null);
            Interlocked.Decrement(ref _activeRoutes);
            _freeSlots.Push(routeId.SlotIndex);
            return true;
        }
    }

    /// <summary>Clears all routes and drops every strong target reference on session shutdown.</summary>
    public void ClearAll()
    {
        lock (_gate)
        {
            for (var p = 0; p < _pages.Length; p++)
            {
                var page = _pages[p];
                if (page is null)
                    continue;
                for (var i = 0; i < page.Length; i++)
                {
                    var slot = page[i];
                    if (slot is null)
                        continue;
                    Volatile.Write(ref slot.Draining, 1);
                    Volatile.Write(ref slot.Generation, 0);
                    Volatile.Write(ref slot.Target, null);
                }
                Volatile.Write(ref _pages[p], null);
            }
            _freeSlots.Clear();
            _nextFreshSlot = 1;
            Volatile.Write(ref _activeRoutes, 0);
        }
    }

    private Slot GetOrCreateSlotLocked(uint slotIndex)
    {
        var pageIndex = (int)(slotIndex >> PageShift);
        var page = _pages[pageIndex];
        if (page is null)
        {
            page = new Slot[PageSize];
            Volatile.Write(ref _pages[pageIndex], page);
        }
        var offset = (int)(slotIndex & PageMask);
        var slot = page[offset];
        if (slot is null)
        {
            slot = new Slot();
            Volatile.Write(ref page[offset], slot);
        }
        return slot;
    }

    private Slot? TryGetSlotLocked(RpcRouteId routeId)
    {
        var slotIndex = routeId.SlotIndex;
        var expectedGen = routeId.Generation;
        if (slotIndex == 0 || expectedGen == 0)
            return null;
        var pageIndex = (int)(slotIndex >> PageShift);
        if ((uint)pageIndex >= (uint)_pages.Length)
            return null;
        var page = _pages[pageIndex];
        var slot = page?[slotIndex & PageMask];
        return slot is not null && Volatile.Read(ref slot.Generation) == expectedGen ? slot : null;
    }
}
