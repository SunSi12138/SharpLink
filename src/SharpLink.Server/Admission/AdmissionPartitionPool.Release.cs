namespace SharpLink.Server;

internal sealed partial class AdmissionPartitionPool
{
    private bool _hasPendingIdleTimestamps;

    internal void Release(AdmissionPartitionRuntimeGeneration generation)
    {
        var entry = generation.Entry!;
        List<IDisposable>? dispose = null;
        try
        {
            lock (_gate)
            {
                if (--generation.References < 0)
                    throw new InvalidOperationException("Admission partition runtime generation reference count underflowed.");
                if (--entry.References < 0)
                    throw new InvalidOperationException("Admission partition reference count underflowed.");

                CollectRetiredGenerationsLocked(entry, ref dispose);
                CollectRetiredPoliciesLocked();
                long now;
                try
                {
                    now = _timeProvider.GetTimestamp();
                }
                catch (Exception)
                {
                    if (entry.References == 0)
                    {
                        entry.IdleTimestampPending = true;
                        _hasPendingIdleTimestamps = true;
                    }
                    throw;
                }

                if (entry.References == 0)
                    MarkIdleLocked(entry, now);
                CollectIdleEntriesIfDueLocked(now, stopAfterOne: false, ref dispose);
            }
        }
        catch (Exception)
        {
            // These states may no longer be reachable from any generation.
            try { DisposeReleasedStates(dispose); }
            catch (Exception) { }
            throw;
        }
        DisposeReleasedStates(dispose);
    }

    private void MarkIdleLocked(AdmissionPartitionEntry entry, long now)
    {
        entry.IdleTimestampPending = false;
        entry.IdleSince = now;
        entry.IsIdle = true;
        if (!_hasIdleExpiryHint)
        {
            _earliestIdleSince = now;
            _hasIdleExpiryHint = true;
        }
    }

    private void CollectIdleEntriesIfDueLocked(long now, bool stopAfterOne, ref List<IDisposable>? dispose)
    {
        // A failed sample has no idle timestamp. Stamp only after this same clock
        // recovers, so a still-resident partition never loses rate history early.
        if (_hasPendingIdleTimestamps)
        {
            foreach (var entry in _entries.Values)
            {
                if (!entry.IdleTimestampPending)
                    continue;
                if (entry.References == 0)
                    MarkIdleLocked(entry, now);
                else
                    entry.IdleTimestampPending = false;
            }
            _hasPendingIdleTimestamps = false;
        }
        if (!_hasIdleExpiryHint ||
            _timeProvider.GetElapsedTime(_earliestIdleSince, now) < _options.IdleTimeout)
            return;
        CollectIdleEntriesLocked(now, stopAfterOne, ref dispose);
    }

    private static void DisposeReleasedStates(List<IDisposable>? states)
    {
        if (states is null)
            return;

        Exception? failure = null;
        foreach (var state in states)
        {
            try { state.Dispose(); }
            catch (Exception exception) { failure ??= exception; }
        }

        if (failure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
    }
}
