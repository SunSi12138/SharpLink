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
    private const int FirstPageSize = 4;

    private readonly Lock _gate = new();
    private readonly uint _maxSlots;
    private Stack<uint>? _freeSlots;
    private Slot?[]?[] _pages = [];
    private uint _nextFreshSlot = 1; // Slot 0 is reserved invalid.
    private ulong _nextGeneration = 1; // Generation 0 is reserved invalid.
    private int _activeRoutes;

    // Never publish a second generation through an existing Slot. A reader
    // paused before incrementing ActiveCalls can still hold that object after
    // release, even though no dispatch lease was outstanding at retirement.
    internal sealed class Slot(ulong generation, TTarget target)
    {
        public readonly ulong Generation = generation;
        public TTarget? Target = target;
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
            if (_nextGeneration > RpcRouteId.MaxGeneration)
                throw new InvalidOperationException("Session route generation space exhausted.");

            var reuse = _freeSlots is { Count: > 0 };
            var slotIndex = reuse ? _freeSlots!.Peek() : _nextFreshSlot;
            if (slotIndex > _maxSlots)
                throw new InvalidOperationException("Session route table capacity exhausted.");

            // Do not consume capacity if growing a directory or page fails.
            var generation = _nextGeneration;
            var page = GetOrCreatePageLocked(slotIndex);
            var slot = new Slot(generation, target);
            if (reuse)
                _freeSlots!.Pop();
            else
                _nextFreshSlot++;
            _nextGeneration++;
            Volatile.Write(ref page[slotIndex & PageMask], slot);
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
        var offset = (int)(slotIndex & PageMask);
        if (page is null || (uint)offset >= (uint)page.Length)
        {
            target = null;
            lease = default;
            return false;
        }

        var slot = Volatile.Read(ref page[offset]);
        if (slot is null || slot.Generation != expectedGen || Volatile.Read(ref slot.Draining) != 0)
        {
            target = null;
            lease = default;
            return false;
        }

        Interlocked.Increment(ref slot.ActiveCalls);
        if (Volatile.Read(ref slot.Draining) == 0 &&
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

            var page = _pages[routeId.SlotIndex >> PageShift]!;
            Volatile.Write(ref page[routeId.SlotIndex & PageMask], null);
            Volatile.Write(ref slot.Target, null);
            if (Interlocked.Decrement(ref _activeRoutes) == 0)
                ResetStorageLocked();
            else
                (_freeSlots ??= new Stack<uint>()).Push(routeId.SlotIndex);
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
                    Volatile.Write(ref slot.Target, null);
                }
                Volatile.Write(ref _pages[p], null);
            }
            ResetStorageLocked();
            Volatile.Write(ref _activeRoutes, 0);
        }
    }

    private void ResetStorageLocked()
    {
        // All published slots have been closed and stripped of targets. An old
        // reader may still hold one, so keep the generation counter monotonic.
        Volatile.Write(ref _pages, Array.Empty<Slot?[]?>());
        _freeSlots = null;
        _nextFreshSlot = 1;
    }

    private Slot?[] GetOrCreatePageLocked(uint slotIndex)
    {
        var pageIndex = (int)(slotIndex >> PageShift);
        var pages = _pages;
        if (pageIndex >= pages.Length)
        {
            // Slot zero is reserved, so an exact multiple of PageSize needs
            // one more directory entry. Existing pages must remain shared with
            // readers that captured the old directory before this publication.
            var limit = (int)(_maxSlots >> PageShift) + 1;
            var length = Math.Min(limit, Math.Max(pageIndex + 1, pages.Length * 2));
            var expanded = new Slot?[]?[length];
            Array.Copy(pages, expanded, pages.Length);
            var first = new Slot?[pageIndex == 0 ? FirstPageSize : PageSize];
            expanded[pageIndex] = first;
            Volatile.Write(ref _pages, expanded);
            return first;
        }
        var page = pages[pageIndex];
        var offset = (int)(slotIndex & PageMask);
        if (page is null || offset >= page.Length)
        {
            // Only the first page grows in place in its directory (4 → 16 → 64).
            // Copy references, never slot state. A reader of the old page sees
            // the same drain flag, lease count and target clearing as a new reader.
            var length = page is null ? PageSize : Math.Min(page.Length * 4, PageSize);
            var larger = new Slot?[length];
            page?.CopyTo(larger, 0);
            Volatile.Write(ref pages[pageIndex], larger);
            page = larger;
        }
        return page;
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
        var offset = (int)(slotIndex & PageMask);
        var slot = page is not null && offset < page.Length ? page[offset] : null;
        return slot is not null && slot.Generation == expectedGen ? slot : null;
    }
}
