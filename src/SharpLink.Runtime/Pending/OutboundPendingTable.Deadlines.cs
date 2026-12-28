namespace SharpLink.Runtime;

internal sealed partial class OutboundPendingTable
{
    private bool TryTakeExpiredCall(
        ref PendingCall? slot,
        PendingCall expected,
        long expectedId,
        out PendingCall? call)
    {
        lock (expected.CompletionGate)
        {
            // A previous timer can fire between slot publication and MarkRegistered.
            // Registration will observe the deadline again. Leave the slot in place
            // instead of claiming it and waiting on the registering thread.
            if (!ReferenceEquals(Volatile.Read(ref slot), expected) ||
                expected.Id != expectedId || !expected.IsRegistered ||
                !TrySampleDeadline(ref slot, expected, expectedId, out var expired) || !expired)
            {
                call = null;
                return false;
            }

            if (!ReferenceEquals(Interlocked.CompareExchange(ref slot, null, expected), expected))
            {
                call = null;
                return false;
            }

            call = expected;
            return true;
        }
    }

    private void ScanExpiredDeadlines()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        Exception? clockFailure = null;
        var slots = Volatile.Read(ref _slots);
        if (slots is null)
        {
            ScanSlotDeadline(ref _inlineSlot, ref clockFailure);
            slots = Volatile.Read(ref _transitionSlots);
        }
        if (slots is not null)
        {
            for (var index = 0; index < slots.Length; index++)
            {
                if (!TryPinForScan(ref _pagePins[index]))
                    continue;
                try
                {
                    foreach (ref var cell in slots[index].Cells!.AsSpan())
                        ScanSlotDeadline(ref cell, ref clockFailure);
                }
                finally
                {
                    try { ReleasePage(index); }
                    catch (ThreadInterruptedException error) { ReportDeadlineCleanupFailure(error); }
                }
            }
        }

        // Preserve the first provider failure after giving the other slots their wake-up.
        if (clockFailure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(clockFailure).Throw();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ScanSlotDeadline(ref PendingCall? slot, ref Exception? clockFailure)
    {
        var call = Volatile.Read(ref slot);
        if (call is null)
            return;

        // The authoritative deadline, full ID and removal are still checked
        // together, even if the directory was published after this read.
        var expectedId = call.Id;
        var deadline = call.Deadline;
        if (deadline.HasValue)
            ScanLiveDeadline(ref slot, call, expectedId, deadline, ref clockFailure);
    }

    private void ScanLiveDeadline(ref PendingCall? slot, PendingCall call, long expectedId,
        RpcDeadline deadline, ref Exception? clockFailure)
    {
        PendingCall? expiredCall = null;
        try
        {
            if (deadline.IsExpired(_timeProvider) &&
                !TryTakeExpiredCall(ref slot, call, expectedId, out expiredCall))
                return;
        }
        catch (Exception failure)
        {
            // A failed sample cannot decide expiry. A reentrant clock may also have replaced the call.
            clockFailure ??= failure;
            if (!call.MatchesSlot(ref slot, expectedId))
                return;
        }

        if (expiredCall is null)
        {
            try { _deadlineScheduler.Observe(deadline); }
            catch (Exception failure)
            {
                clockFailure ??= failure;
                // A failed comparison leaves the previous (possibly later) deadline armed.
                // Retry once after Observe releases its gate, unless the clock replaced this call.
                if (!call.MatchesSlot(ref slot, expectedId))
                    return;
                try { _deadlineScheduler.Observe(deadline); }
                catch { /* Preserve the first failure and continue scanning the other slots. */ }
            }
            return;
        }

        // A timer has no synchronous operation caller to receive notification failures.
        // Report them after releasing the slot, then keep scanning and rearming other calls.
        var emptyPayload = ReadOnlySequence<byte>.Empty;
        List<Exception>? failures = null;
        DrainTakenCall(expiredCall, PendingCallCompletionReason.DeadlineExceeded, null, ref emptyPayload, ref failures);
        if (failures is null)
            return;
        foreach (var failure in failures)
            ReportDeadlineCleanupFailure(failure);
    }

    private void ReportDeadlineCleanupFailure(Exception failure)
    {
        try { _owner.OnDeadlineCompletionFailed(failure); }
        catch { /* A diagnostic sink cannot interrupt the timer. */ }
    }

    // Caller has checked the slot and ID under CompletionGate. The gate is
    // reentrant: an application clock can synchronously cancel the call and
    // rent the same pooled object into this slot before GetTimestamp returns.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TrySampleDeadline(ref PendingCall? slot, PendingCall current, long id, out bool expired)
    {
        if (current.Deadline.HasValue)
            return TrySampleLiveDeadline(ref slot, current, id, out expired);

        expired = false;
        return true;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool TrySampleLiveDeadline(ref PendingCall? slot, PendingCall current, long id, out bool expired)
    {
        expired = current.Deadline.IsExpired(_timeProvider);
        return ReferenceEquals(_timeProvider, TimeProvider.System) ||
            ReferenceEquals(Volatile.Read(ref slot), current) && current.Id == id;
    }
}
