using System.Runtime.CompilerServices;
using System.Threading.RateLimiting;

namespace SharpLink.Server;

internal sealed class AdmissionRequest(
    AdmissionLimiterSlot[] slots,
    int slotCount,
    AdmissionPartitionRuntimeGeneration? partition) : IDisposable
{
    private AdmissionPartitionRuntimeGeneration? _partition = partition;
    private RateLimitLease?[]? _retainedLeases;
    private readonly bool _tracksConcurrencyTargetVersion =
        slotCount > 1 && (slotCount == slots.Length
            ? HasMultipleVersionedConcurrencySlots(new FlatSlots(slots), slotCount)
            : HasMultipleVersionedConcurrencySlots(new MixedSlots(slots, partition!.Runtime), slotCount));

    internal bool HasSingleSlot => slotCount == 1;

    internal bool TracksConcurrencyTargetVersion => _tracksConcurrencyTargetVersion;

    internal bool TryAcquire(
        AdmissionStateKernel owner,
        out AdmissionLease? admissionLease,
        out AdmissionLimiterSlot failedSlot)
        => TryAcquireCore(owner, null, null, out admissionLease, out failedSlot);

    internal bool TryAcquireUsing(
        AdmissionStateKernel owner,
        IAdmissionLimiter suppliedLimiter,
        RateLimitLease suppliedLease,
        out AdmissionLease? admissionLease,
        out AdmissionLimiterSlot failedSlot)
        => TryAcquireCore(owner, suppliedLimiter, suppliedLease, out admissionLease, out failedSlot);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryAcquireCore(
        AdmissionStateKernel owner,
        IAdmissionLimiter? suppliedLimiter,
        RateLimitLease? suppliedLease,
        out AdmissionLease? admissionLease,
        out AdmissionLimiterSlot failedSlot)
    {
        if (slotCount == 1)
            return AdmissionSingleSlot.TryAcquire(
                owner,
                slots[0],
                suppliedLimiter,
                suppliedLease,
                ref _partition,
                out admissionLease,
                out failedSlot);

        return slotCount == slots.Length
            ? TryAcquireMultiple(new FlatSlots(slots), owner, suppliedLimiter, suppliedLease, out admissionLease, out failedSlot)
            : TryAcquireMultiple(new MixedSlots(slots, _partition!.Runtime), owner, suppliedLimiter, suppliedLease,
                out admissionLease, out failedSlot);
    }

    private bool TryAcquireMultiple<TSlots>(
        TSlots descriptors, AdmissionStateKernel owner, IAdmissionLimiter? suppliedLimiter, RateLimitLease? suppliedLease,
        out AdmissionLease? admissionLease, out AdmissionLimiterSlot failedSlot)
        where TSlots : struct, IAdmissionSlots
    {
        var retainedLeases = _retainedLeases;
        var useInlineLeases = slotCount == 2;
        InlineAttemptLeases inlineLeases = default;
        RateLimitLease?[]? leaseArray = null;
        scoped Span<RateLimitLease?> leases = default;
        if (useInlineLeases)
            leases = inlineLeases;
        var currentSuppliedLimiter = suppliedLimiter;
        var currentSuppliedLease = suppliedLease;
        var suppliedIndex = -1;
        if (currentSuppliedLease is not null)
        {
            for (var index = 0; index < slotCount; index++)
            {
                ref readonly var descriptor = ref descriptors.Get(index);
                if (!ReferenceEquals(descriptor.Limiter, currentSuppliedLimiter))
                    continue;
                suppliedIndex = index;
                if (descriptor.RetainOnFailure)
                {
                    try
                    {
                        retainedLeases = RetainLease(index, currentSuppliedLease);
                    }
                    catch (OutOfMemoryException)
                    {
                        RollbackAfterRetentionStorageFailure(default, 0, currentSuppliedLease, index);
                        throw;
                    }
                }
                break;
            }
            if (suppliedIndex < 0)
            {
                currentSuppliedLease.Dispose();
                throw new InvalidOperationException("The supplied admission limiter is not part of this request.");
            }
        }

        while (true)
        {
            var targetVersion = _tracksConcurrencyTargetVersion
                ? owner.ReadStableConcurrencyTargetVersion()
                : 0;

            if (_tracksConcurrencyTargetVersion &&
                currentSuppliedLease is not null &&
                currentSuppliedLimiter is ResizableConcurrencyState suppliedConcurrency &&
                suppliedConcurrency.TracksTargetVersion &&
                !suppliedConcurrency.IsLeaseFromTargetVersion(currentSuppliedLease, targetVersion))
            {
                currentSuppliedLease.Dispose();
                currentSuppliedLease = null;
                currentSuppliedLimiter = null;
                suppliedIndex = -1;
            }

            var failedIndex = -1;
            failedSlot = default;
            for (var index = 0; index < slotCount; index++)
            {
                ref readonly var descriptor = ref descriptors.Get(index);
                var lease = retainedLeases?[index] ??
                    (index == suppliedIndex && currentSuppliedLease is not null
                        ? currentSuppliedLease
                        : descriptor.Limiter.AttemptAcquire(1));

                if (!lease.IsAcquired)
                {
                    lease.Dispose();
                    if (!leases.IsEmpty)
                        DisposeAttemptLeases(leases, index, retainedLeases);
                    if (currentSuppliedLease is not null &&
                        suppliedIndex > index &&
                        !ReferenceEquals(retainedLeases?[suppliedIndex], currentSuppliedLease))
                    {
                        currentSuppliedLease.Dispose();
                    }
                    failedIndex = index;
                    failedSlot = descriptor;
                    break;
                }

                if (leases.IsEmpty)
                {
                    try
                    {
                        leaseArray = new RateLimitLease?[slotCount];
                        leases = leaseArray;
                    }
                    catch (OutOfMemoryException)
                    {
                        ReleaseGrantsAfterAttemptStorageFailure(lease, index, currentSuppliedLease, suppliedIndex);
                        throw;
                    }
                }
                leases[index] = lease;
                // Keep a rate receipt only if another slot or a target change could roll back this attempt.
                if (descriptor.RetainOnFailure && (index + 1 < slotCount || _tracksConcurrencyTargetVersion))
                {
                    try
                    {
                        retainedLeases = RetainLease(index, lease);
                    }
                    catch (OutOfMemoryException)
                    {
                        RollbackAfterRetentionStorageFailure(leases, index + 1, currentSuppliedLease, suppliedIndex);
                        throw;
                    }
                }
            }

            if (failedIndex >= 0)
            {
                if (_tracksConcurrencyTargetVersion &&
                    !owner.IsConcurrencyTargetVersionCurrent(targetVersion))
                {
                    ResetSuppliedConcurrency(
                        ref currentSuppliedLimiter,
                        ref currentSuppliedLease,
                        ref suppliedIndex);
                    continue;
                }

                admissionLease = null;
                return false;
            }

            if (_tracksConcurrencyTargetVersion &&
                !owner.IsConcurrencyTargetVersionCurrent(targetVersion))
            {
                DisposeAttemptLeases(leases, slotCount, retainedLeases);
                ResetSuppliedConcurrency(
                    ref currentSuppliedLimiter,
                    ref currentSuppliedLease,
                    ref suppliedIndex);
                continue;
            }

            if (useInlineLeases)
            {
                // Allocate before surrendering the request's ownership. If allocation fails,
                // the existing cold rollback still sees the raw pin and both grants.
                try
                {
                    admissionLease = new AdmissionLease(leases[0]!, leases[1]!, _partition);
                }
                catch (OutOfMemoryException)
                {
                    RollbackAfterRetentionStorageFailure(leases, slotCount, currentSuppliedLease, suppliedIndex);
                    throw;
                }

                if (retainedLeases is not null)
                    Array.Clear(retainedLeases, 0, slotCount);
                Interlocked.Exchange(ref _partition, null);
                admissionLease.PublishInlinePair(owner);
            }
            else
            {
                if (retainedLeases is not null)
                    Array.Clear(retainedLeases, 0, slotCount);
                var ownedPartition = Interlocked.Exchange(ref _partition, null);
                admissionLease = new AdmissionLease(owner, leaseArray ?? Array.Empty<RateLimitLease?>(), ownedPartition);
            }
            failedSlot = default;
            return true;
        }
    }

    public void Dispose()
    {
        if (_retainedLeases is not null)
            for (var index = _retainedLeases.Length - 1; index >= 0; index--)
                Interlocked.Exchange(ref _retainedLeases[index], null)?.Dispose();
        AdmissionPartitionRuntimeGeneration.ReleasePin(ref _partition);
    }

    private void ReleaseGrantsAfterAttemptStorageFailure(
        RateLimitLease lease, int index, RateLimitLease? suppliedLease, int suppliedIndex)
    {
        // No attempt storage exists yet, so these grants are not visible to earlier-attempt cleanup.
        try
        {
            if (!ReferenceEquals(_retainedLeases?[index], lease))
                lease.Dispose();
        }
        finally
        {
            try
            {
                if (suppliedLease is not null && suppliedIndex > index &&
                    !ReferenceEquals(_retainedLeases?[suppliedIndex], suppliedLease))
                    suppliedLease.Dispose();
            }
            finally
            {
                Dispose();
            }
        }
    }

    private void RollbackAfterRetentionStorageFailure(
        Span<RateLimitLease?> attempt, int recordedCount, RateLimitLease? suppliedLease, int suppliedIndex)
    {
        // The ordinary rollback is unchanged. Preserve the original storage OOM,
        // and do not let a second failure while returning one grant leak the rest.
        var retained = _retainedLeases;
        if (!attempt.IsEmpty)
        {
            for (var index = recordedCount - 1; index >= 0; index--)
            {
                var lease = attempt[index];
                attempt[index] = null;
                if (!ReferenceEquals(retained?[index], lease))
                    DisposeAfterRetentionFailure(lease);
            }
        }
        if (suppliedLease is not null && suppliedIndex >= recordedCount &&
            !ReferenceEquals(retained?[suppliedIndex], suppliedLease))
            DisposeAfterRetentionFailure(suppliedLease);
        if (retained is not null)
        {
            for (var index = retained.Length - 1; index >= 0; index--)
                DisposeAfterRetentionFailure(Interlocked.Exchange(ref retained[index], null));
        }
        AdmissionPartitionRuntimeGeneration.ReleasePinPreservingFailure(ref _partition);
    }

    private static void DisposeAfterRetentionFailure(IDisposable? owner)
    {
        try { owner?.Dispose(); }
        catch (Exception) { /* Keep the original storage OOM and continue returning ownership. */ }
    }

    private static void DisposeAttemptLeases(
        Span<RateLimitLease?> leases,
        int count,
        RateLimitLease?[]? retainedLeases)
    {
        for (var index = count - 1; index >= 0; index--)
        {
            var lease = leases[index];
            leases[index] = null;
            if (lease is not null && !ReferenceEquals(retainedLeases?[index], lease))
                lease.Dispose();
        }
    }

    private static void ResetSuppliedConcurrency(
        ref IAdmissionLimiter? suppliedLimiter,
        ref RateLimitLease? suppliedLease,
        ref int suppliedIndex)
    {
        if (suppliedLimiter is not ResizableConcurrencyState concurrency ||
            !concurrency.TracksTargetVersion)
        {
            return;
        }

        suppliedLimiter = null;
        suppliedLease = null;
        suppliedIndex = -1;
    }

    private RateLimitLease?[] RetainLease(int index, RateLimitLease lease)
    {
        var retained = _retainedLeases ??= new RateLimitLease?[slotCount];
        retained[index] = lease;
        return retained;
    }

    [InlineArray(2)]
    private struct InlineAttemptLeases
    {
        private RateLimitLease? _first;
    }

    private interface IAdmissionSlots
    {
        ref readonly AdmissionLimiterSlot Get(int index);
    }

    private readonly struct FlatSlots(AdmissionLimiterSlot[] slots) : IAdmissionSlots
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ref readonly AdmissionLimiterSlot Get(int index) => ref slots[index];
    }

    private readonly struct MixedSlots(AdmissionLimiterSlot[] prefix, AdmissionRuleRuntime suffix) : IAdmissionSlots
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ref readonly AdmissionLimiterSlot Get(int index)
        {
            if ((uint)index < (uint)prefix.Length)
                return ref prefix[index];
            // The request's raw partition pin protects the suffix until the last slot use.
            return ref suffix.GetBorrowedSlot(index - prefix.Length);
        }
    }

    private static bool HasMultipleVersionedConcurrencySlots<TSlots>(TSlots descriptors, int slotCount)
        where TSlots : struct, IAdmissionSlots
    {
        var count = 0;
        for (var index = 0; index < slotCount; index++)
        {
            if (descriptors.Get(index).Limiter is not ResizableConcurrencyState { TracksTargetVersion: true })
                continue;
            if (++count > 1)
                return true;
        }
        return false;
    }
}
