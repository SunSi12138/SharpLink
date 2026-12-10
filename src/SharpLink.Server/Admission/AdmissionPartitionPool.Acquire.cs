namespace SharpLink.Server;

internal sealed partial class AdmissionPartitionPool
{
    internal AdmissionPartitionLease? TryAcquire(SharpLinkAdmissionContext context)
        => TryAcquire(context, CurrentPolicyForBinding);

    internal AdmissionPartitionLease? TryAcquire(
        SharpLinkAdmissionContext context,
        AdmissionPartitionPolicyGeneration requestedPolicy)
    {
        var generation = TryPin(context, requestedPolicy);
        return generation is null ? null : new AdmissionPartitionLease(this, generation);
    }

    internal AdmissionPartitionRuntimeGeneration? TryPin(
        SharpLinkAdmissionContext context,
        AdmissionPartitionPolicyGeneration requestedPolicy)
    {
        ArgumentNullException.ThrowIfNull(requestedPolicy);
        if (!ReferenceEquals(requestedPolicy.Owner, this))
            throw new InvalidOperationException("Admission partition policy belongs to a different namespace.");

        var selected = _selector(context);
        if (selected is { Length: > 256 })
            throw new InvalidOperationException("Admission partition keys cannot exceed 256 characters.");
        var key = string.IsNullOrEmpty(selected)
            ? AdmissionPartitionKey.Default
            : AdmissionPartitionKey.ForUser(selected);

        AfterKeyResolvedBeforeEntryLockForTests?.Invoke();

        while (true)
        {
            var targetVersion = _kernel.ReadStableConcurrencyTargetVersion();
            List<IDisposable>? dispose = null;
            AdmissionPartitionRuntimeGeneration? pin = null;
            var capacityRejected = false;

            lock (_gate)
            {
                if (Volatile.Read(ref _disposed) != 0)
                    return null;
                if (!_kernel.IsConcurrencyTargetVersionCurrent(targetVersion))
                    continue;

                if (!_entries.TryGetValue(key, out var entry))
                {
                    CollectIdleEntriesIfDueLocked(
                        _timeProvider.GetTimestamp(),
                        stopAfterOne: false,
                        ref dispose);
                    if (_entries.Count >= _options.MaxPartitions)
                    {
                        capacityRejected = true;
                    }
                    else
                    {
                        entry = CreateEntryForLivePoliciesLocked(requestedPolicy);
                        _entries.Add(key, entry);
                        SharpLinkTelemetry.AddAdmissionActivePartitions(1);
                    }
                }

                if (!capacityRejected)
                {
                    var liveEntry = entry!;
                    var generation = FindGenerationLocked(liveEntry, requestedPolicy) ??
                        throw new InvalidOperationException(
                            "Captured admission partition policy generation is missing from a live entry.");
                    liveEntry.References++;
                    generation.References++;
                    liveEntry.IsIdle = false;
                    pin = generation;
                }
            }

            if (dispose is not null)
                CompleteCollectedStateDisposals(dispose, ref pin);
            return pin;
        }
    }

    private static void CompleteCollectedStateDisposals(
        List<IDisposable> collected,
        ref AdmissionPartitionRuntimeGeneration? pin)
    {
        try
        {
            DisposeReleasedStates(collected);
        }
        catch (Exception)
        {
            AdmissionPartitionRuntimeGeneration.ReleasePinPreservingFailure(ref pin);
            throw;
        }
    }
}
