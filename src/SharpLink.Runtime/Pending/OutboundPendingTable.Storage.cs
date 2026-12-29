namespace SharpLink.Runtime;

partial class OutboundPendingTable
{
    private const int PageShift = 8;
    private const int PageSize = 1 << PageShift;
    private const int PageMask = PageSize - 1;
    private const int Detached = int.MinValue;

    private const int GroupShift = 4;
    private const int GroupSize = 1 << GroupShift;
    private const int GroupMask = GroupSize - 1;
    private int PageCount => (_capacity + PageMask) >> PageShift;

    private struct PageEntry
    {
        public PendingCall?[]? Cells;
    }

    // Publish the bindings, writer pins and deferred call returns together.
    // Keep the two write-heavy counters on separate arrays. Groups stay put
    // for the lifetime of this table, even as their empty pages detach.
    private sealed class PageGroup
    {
        internal readonly PageEntry[] Entries;
        // The sign bit marks a detached page. Low bits count writers, calls,
        // scans and the warm pin. WarmReturns includes the warm pin itself
        // and the completed calls waiting for the batched decrement.
        internal readonly int[] Pins;
        internal readonly int[] WarmReturns;

        internal PageGroup(int length)
        {
            Entries = new PageEntry[length];
            Pins = new int[length];
            Array.Fill(Pins, Detached);
            WarmReturns = new int[length];
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private PageGroup GroupForPin(int pageIndex) => _transitionSlots![pageIndex >> GroupShift]!;

    // Armed by the connection heartbeat and invalidated by paged registrations.
    private int _idlePageSample;

    // Only the initialization gate changes these. Keep the last opened page warm
    // across short idle gaps and one empty array for overlapping page boundaries.
    private int _warmPage = -1;
    private PendingCall?[]? _sparePage;

    // Four 256-call windows can overlap four replacement windows. Only a
    // connection with more than one page of demand needs the extra reserve.
    private const int MaxBurstPages = 6;
    private const int LowDemandOpenings = 16;
    private PendingCall?[]?[]? _burstPages;
    private int _burstCount;
    private int _lowDemandOpenings;

    internal bool SlotsMaterialized => Volatile.Read(ref _transitionSlots) is not null;
    internal int DeadlineSlotSpan => (Volatile.Read(ref _slots) is null ? 1 : 0) + AttachedSlotCount;

    internal int AttachedSlotCount
    {
        get
        {
            var pages = Volatile.Read(ref _transitionSlots);
            var count = 0;
            if (pages is not null)
            {
                foreach (ref var entry in pages.AsSpan())
                {
                    if (Volatile.Read(ref entry) is not { } group)
                        continue;
                    foreach (ref var page in group.Entries.AsSpan())
                        count += Volatile.Read(ref page.Cells)?.Length ?? 0;
                }
            }
            return count;
        }
    }

    public int Count
    {
        get
        {
            var pages = Volatile.Read(ref _slots);
            var count = 0;
            if (pages is null)
            {
                count = Volatile.Read(ref _inlineSlot) is null ? 0 : 1;
                pages = Volatile.Read(ref _transitionSlots);
            }
            if (pages is null)
                return count;

            var index = -1;
            while (TryPinNextPage(pages, ref index, out var cells))
            {
                try
                {
                    foreach (ref var cell in cells.AsSpan())
                        if (Volatile.Read(ref cell) is not null)
                            count++;
                }
                finally { ReleasePage(index); }
            }
            return count;
        }
    }

    private bool TryInstallInline(PendingCall call, long id)
    {
        lock (_slotsInitializationGate)
        {
            if (_transitionSlots is not null ||
                Interlocked.CompareExchange(ref _inlineSlot, call, null) is not null)
                return false;
            _inlineRequestId = id;
            return true;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ref PendingCall? ReadSlot(long id)
    {
        // The first published directory never changes. One read covers the
        // serial case without consulting the settled registration route.
        var pages = Volatile.Read(ref _transitionSlots);
        if (pages is null)
            return ref _inlineSlot;
        return ref ReadPagedSlot(pages, id);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private ref PendingCall? ReadPagedSlot(PageGroup?[] pages, long id)
    {
        if (id == Volatile.Read(ref _inlineRequestId) && Volatile.Read(ref _inlineSlot) is not null)
            return ref _inlineSlot;

        // Point lookups never install a call. An old byref may see an array reused
        // within this table only. The full ID checks reject any other ring index.
        // A missing page can return an unrelated live inline call. Reject an
        // ID mismatch before taking its gate, then recheck under the gate.
        var index = SlotIndexForId(id);
        var pageIndex = index >> PageShift;
        var group = Volatile.Read(ref pages[pageIndex >> GroupShift]);
        if (group is null ||
            Volatile.Read(ref group.Entries[pageIndex & GroupMask].Cells) is not { } cells)
            return ref _inlineSlot;
        return ref cells[index & PageMask];
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private PageGroup?[] PreparePages()
    {
        lock (_slotsInitializationGate)
        {
            var pages = _transitionSlots;
            if (pages is null)
            {
                pages = new PageGroup?[(PageCount + GroupMask) >> GroupShift];
                Volatile.Write(ref _transitionSlots, pages);
            }

            return pages;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private int GetReservedIndex(PageGroup?[] pages)
    {
        // The directory was published under the same gate as inline installation.
        // From that point the inline ID is fixed and its slot can only become
        // empty. Concurrent registrars can all publish the same settled route.
        if (Volatile.Read(ref _inlineSlot) is not null)
            return SlotIndexForId(Volatile.Read(ref _inlineRequestId));

        Volatile.Write(ref _slots, pages);
        return -1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private PageGroup GroupForRegistration(PageGroup?[] pages, int index)
    {
        var groupIndex = index >> (PageShift + GroupShift);
        return Volatile.Read(ref pages[groupIndex]) ?? CreateGroup(pages, groupIndex);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private PageGroup CreateGroup(PageGroup?[] pages, int groupIndex)
    {
        lock (_slotsInitializationGate)
        {
            if (pages[groupIndex] is { } existing)
                return existing;
            var group = new PageGroup(Math.Min(GroupSize, PageCount));
            Volatile.Write(ref pages[groupIndex], group);
            return group;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool IsOccupied(PageGroup group, int index, int reservedIndex)
    {
        if (index == reservedIndex && Volatile.Read(ref _inlineSlot) is not null)
            return true;
        var cells = Volatile.Read(ref group.Entries[(index >> PageShift) & GroupMask].Cells);
        return cells is not null && Volatile.Read(ref cells[index & PageMask]) is not null;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryInstallPaged(PageGroup group, int index, PendingCall call)
    {
        // Capacity is already held. Only the first writers after an idle
        // sample need to invalidate it, even if their calls finish before
        // the next heartbeat. Plain OneWay never reaches page installation.
        if (Volatile.Read(ref _idlePageSample) != 0)
            Volatile.Write(ref _idlePageSample, 0);

        var pageIndex = index >> PageShift;
        ref var page = ref group.Entries[pageIndex & GroupMask];
        // A single RMW, even when many writers target the same page. If
        // detachment wins first, this writer owns a pin on the next binding.
        if (Interlocked.Increment(ref group.Pins[pageIndex & GroupMask]) < 0)
            OpenPage(group, pageIndex, call);

        // The optimistic occupancy check can race a detach. Always obtain the
        // authoritative array after pinning, then hand the pin to the CAS winner.
        call.PageIndex = pageIndex;
        if (Interlocked.CompareExchange(ref page.Cells![index & PageMask], call, null) is null)
            return true;
        ReturnUnpublishedCall(pageIndex, call);
        return false;
    }

    // A scan never creates a group. Late registrations self-check disposal,
    // GoAway and deadlines, just as they do when a scan has passed a page.
    private static bool TryPinNextPage(PageGroup?[] pages, ref int index, out PendingCall?[] cells)
    {
        while (++index < pages.Length * GroupSize)
        {
            var group = Volatile.Read(ref pages[index >> GroupShift]);
            if (group is null)
            {
                index |= GroupMask;
                continue;
            }
            var offset = index & GroupMask;
            if (offset >= group.Pins.Length)
                break;
            if (!TryPinForScan(ref group.Pins[offset]))
                continue;
            cells = group.Entries[offset].Cells!;
            return true;
        }
        cells = null!;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryPinForScan(ref int pagePins)
    {
        // Scans never open pages. A successful CAS pins the current binding,
        // even if the count changed away and back since the first read.
        var pins = Volatile.Read(ref pagePins);
        while (pins > 0)
        {
            var observed = Interlocked.CompareExchange(ref pagePins, pins + 1, pins);
            if (observed == pins)
                return true;
            pins = observed;
        }
        return false;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void OpenPage(PageGroup group, int pageIndex, PendingCall call)
    {
        ref var page = ref group.Entries[pageIndex & GroupMask];
        try
        {
            lock (_slotsInitializationGate)
            {
                if (Volatile.Read(ref group.Pins[pageIndex & GroupMask]) >= 0)
                    return;

                Volatile.Write(ref page.Cells, TakePageUnderGate(PageCount));

                // Late registrars still self-complete after Dispose. Do not
                // leave a warm pin behind them once the cache is closed.
                if (Volatile.Read(ref _disposed) == 0)
                {
                    _warmPage = pageIndex;
                    Interlocked.Increment(ref group.Pins[pageIndex & GroupMask]);
                    // One stands for the warm pin itself. Zero closes the batch.
                    Volatile.Write(ref group.WarmReturns[pageIndex & GroupMask], 1);
                }

                // Publish without losing concurrent writers' reservations.
                Interlocked.And(ref group.Pins[pageIndex & GroupMask], int.MaxValue);
            }
        }
        catch
        {
            ReturnUnpublishedCall(pageIndex, call);
            throw;
        }
    }

    private void ReturnUnpublishedCall(int pageIndex, PendingCall call)
    {
        try { ReleasePage(pageIndex); }
        finally { call.ReturnUnused(); }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ReleasePage(int pageIndex)
    {
        if (Interlocked.Decrement(ref GroupForPin(pageIndex).Pins[pageIndex & GroupMask]) == 0)
            DetachPage(pageIndex);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ReleaseCallPage(int pageIndex, ref List<Exception>? failures)
    {
        // Responses usually arrive on one reader while many registrars pin
        // this page. Hand the call pin to the warm page instead of writing
        // their counter. Bound the batch even if IDs keep wrapping on one page.
        ref var returns = ref GroupForPin(pageIndex).WarmReturns[pageIndex & GroupMask];
        var count = Volatile.Read(ref returns);
        if (count is > 0 and < PageSize &&
            Interlocked.CompareExchange(ref returns, count + 1, count) == count)
            return;

        // A cold page, a full batch or any contention takes the direct path.
        // Our own pin rules out detach/rebind until one of these updates wins.
        ReleasePageDuringDrain(pageIndex, ref failures);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ReleasePageDuringDrain(int pageIndex, ref List<Exception>? failures)
    {
        if (Interlocked.Decrement(ref GroupForPin(pageIndex).Pins[pageIndex & GroupMask]) == 0)
            DetachPageDuringDrain(pageIndex, ref failures);
    }

    private void DetachPageDuringDrain(int pageIndex, ref List<Exception>? failures)
    {
        try { DetachPage(pageIndex); }
        catch (ThreadInterruptedException error) { (failures ??= []).Add(error); }
    }

    // The slot has already been cleared. Defer an interrupt until page ownership
    // is settled, then let the terminal drain report it after notifying the caller
    // and releasing capacity. No user code runs under this gate.
    private ThreadInterruptedException? EnterPageCleanupGate()
    {
        ThreadInterruptedException? interrupted = null;
        while (true)
        {
            try
            {
                Monitor.Enter(_slotsInitializationGate);
                return interrupted;
            }
            catch (ThreadInterruptedException error) { interrupted ??= error; }
        }
    }

    private void DetachPage(int pageIndex)
    {
        var interrupted = EnterPageCleanupGate();
        try
        {
            // Race the next writer's increment. Either it keeps the current
            // binding alive or it must enter the gate after this detach.
            var group = GroupForPin(pageIndex);
            var offset = pageIndex & GroupMask;
            if (Interlocked.CompareExchange(ref group.Pins[offset], Detached, 0) == 0)
            {
                ref var page = ref group.Entries[offset];
                // All cells are empty now. Never lend this array to another
                // table whose IDs could match a suspended point lookup.
                if (Volatile.Read(ref _disposed) == 0)
                {
                    if (_sparePage is null)
                        _sparePage = page.Cells;
                    else if (_burstPages is { } burst && _burstCount < burst.Length)
                        burst[_burstCount++] = page.Cells;
                }
                Volatile.Write(ref page.Cells, null);
            }
        }
        finally { Monitor.Exit(_slotsInitializationGate); }
        if (interrupted is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(interrupted).Throw();
    }

    private PendingCall?[] TakePageUnderGate(int pageCount)
    {
        // Age the reserve only on page openings, keeping the per-call fast path
        // free of extra cache accounting and avoiding a timer for every connection.
        if (pageCount > 2 && ActiveCount > PageSize && Volatile.Read(ref _disposed) == 0)
        {
            _burstPages ??= new PendingCall?[Math.Min(MaxBurstPages, pageCount - 2)][];
            _lowDemandOpenings = 0;
        }
        else if (_burstPages is not null && ++_lowDemandOpenings >= LowDemandOpenings)
        {
            _burstPages = null;
            _burstCount = 0;
        }

        // Take an existing spare before retiring the warm page. A full cache
        // would otherwise drop one of its eight arrays on every burst.
        var spare = _sparePage;
        _sparePage = null;
        ReleaseWarmPage();
        if (spare is not null)
            return spare;
        if (_sparePage is { } released)
        {
            _sparePage = null;
            return released;
        }
        if (_burstCount == 0)
            return new PendingCall?[Math.Min(PageSize, _capacity)];
        var pages = _burstPages!;
        var cells = pages[--_burstCount]!;
        pages[_burstCount] = null;
        return cells;
    }

    private void ReleaseWarmPage()
    {
        var pageIndex = _warmPage;
        if (pageIndex < 0)
            return;
        _warmPage = -1;
        // Every racing completion either joined this batch before the exchange
        // or will subtract its own pin. Scans always release independently.
        var group = GroupForPin(pageIndex);
        var offset = pageIndex & GroupMask;
        var count = Interlocked.Exchange(ref group.WarmReturns[offset], 0);
        if (Interlocked.Add(ref group.Pins[offset], -count) == 0)
            DetachPage(pageIndex);
    }

    // Only one heartbeat loop samples this table. Arm before reading capacity
    // so a racing registration either sees the sample or is already counted.
    internal void TrimIdlePageReserve()
    {
        if (Volatile.Read(ref _warmPage) < 0 && Volatile.Read(ref _sparePage) is null &&
            Volatile.Read(ref _burstPages) is null)
            return;

        var previouslyIdle = Interlocked.Exchange(ref _idlePageSample, 1) != 0;
        if (ActiveCount != 0)
        {
            Volatile.Write(ref _idlePageSample, 0);
            return;
        }
        if (!previouslyIdle || !Monitor.TryEnter(_slotsInitializationGate))
            return;
        try
        {
            if (ActiveCount == 0 && Volatile.Read(ref _idlePageSample) != 0)
            {
                // Give a burst one more quiet interval with its last page warm.
                // A quiet single-page connection can retire it immediately. Use
                // the normal pin protocol: a concurrent writer or scan may still
                // need the binding and will detach it when its final pin leaves.
                if (_sparePage is null && _burstPages is null)
                    ReleaseWarmPage();
                ClearPageReserveUnderGate();
            }
        }
        finally
        {
            Volatile.Write(ref _idlePageSample, 0);
            Monitor.Exit(_slotsInitializationGate);
        }
    }

    private void ClearPageReserveUnderGate()
    {
        _sparePage = null;
        _burstPages = null;
        _burstCount = 0;
        _lowDemandOpenings = 0;
    }

    private void DropPageCache(ref List<Exception>? failures)
    {
        var interrupted = EnterPageCleanupGate();
        try
        {
            ReleaseWarmPage();
            ClearPageReserveUnderGate();
        }
        finally { Monitor.Exit(_slotsInitializationGate); }
        if (interrupted is not null)
            (failures ??= []).Add(interrupted);
    }
}
