using System.Threading.RateLimiting;

namespace SharpLink.Server;

internal sealed class AdmissionRequest(
    AdmissionLimiterSlot[] slots,
    int slotCount,
    AdmissionPartitionLease? partition,
    bool appendPartitionSlots = false) : IDisposable
{
    private AdmissionPartitionLease? _partition = partition;
    private readonly bool _appendPartitionSlots = appendPartitionSlots;
    private readonly RateLimitLease?[]? _retainedLeases = slotCount > 1 &&
        HasRetainedSlot(ViewSlots(slots, partition, appendPartitionSlots), slotCount)
        ? new RateLimitLease?[slotCount]
        : null;
    private readonly bool _tracksConcurrencyTargetVersion = slotCount > 1 &&
        HasMultipleVersionedConcurrencySlots(ViewSlots(slots, partition, appendPartitionSlots), slotCount);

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

    private bool TryAcquireCore(
        AdmissionStateKernel owner,
        IAdmissionLimiter? suppliedLimiter,
        RateLimitLease? suppliedLease,
        out AdmissionLease? admissionLease,
        out AdmissionLimiterSlot failedSlot)
    {
        var retainedLeases = _retainedLeases;

        if (slotCount == 1 && retainedLeases is null)
            return AdmissionSingleSlot.TryAcquire(
                owner,
                slots[0],
                suppliedLimiter,
                suppliedLease,
                ref _partition,
                out admissionLease,
                out failedSlot);

        var descriptors = ViewSlots(slots, _partition, _appendPartitionSlots);
        var leases = slotCount == 0 ? Array.Empty<RateLimitLease?>() : new RateLimitLease?[slotCount];
        var currentSuppliedLimiter = suppliedLimiter;
        var currentSuppliedLease = suppliedLease;
        var suppliedIndex = -1;
        if (currentSuppliedLease is not null)
        {
            for (var index = 0; index < slotCount; index++)
            {
                ref readonly var descriptor = ref descriptors[index];
                if (!ReferenceEquals(descriptor.Limiter, currentSuppliedLimiter))
                    continue;
                suppliedIndex = index;
                if (descriptor.RetainOnFailure)
                    retainedLeases![index] = currentSuppliedLease;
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
                ref readonly var descriptor = ref descriptors[index];
                var lease = retainedLeases?[index] ??
                    (index == suppliedIndex && currentSuppliedLease is not null
                        ? currentSuppliedLease
                        : descriptor.Limiter.AttemptAcquire(1));

                if (!lease.IsAcquired)
                {
                    lease.Dispose();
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

                if (descriptor.RetainOnFailure)
                    retainedLeases![index] = lease;
                leases[index] = lease;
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

            if (retainedLeases is not null)
                Array.Clear(retainedLeases, 0, slotCount);
            var ownedPartition = Interlocked.Exchange(ref _partition, null);
            admissionLease = new AdmissionLease(owner, leases, ownedPartition);
            failedSlot = default;
            return true;
        }
    }

    public void Dispose()
    {
        if (_retainedLeases is not null)
            for (var index = _retainedLeases.Length - 1; index >= 0; index--)
                Interlocked.Exchange(ref _retainedLeases[index], null)?.Dispose();
        Interlocked.Exchange(ref _partition, null)?.Dispose();
    }

    private static void DisposeAttemptLeases(
        RateLimitLease?[] leases,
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

    private static SlotView ViewSlots(AdmissionLimiterSlot[] slots, AdmissionPartitionLease? partition, bool appendPartitionSlots)
        => new(slots, appendPartitionSlots ? partition!.Runtime.SlotDescriptors : default);

    private readonly ref struct SlotView
    {
        private readonly ReadOnlySpan<AdmissionLimiterSlot> _first;
        private readonly ReadOnlySpan<AdmissionLimiterSlot> _second;

        internal SlotView(ReadOnlySpan<AdmissionLimiterSlot> first, ReadOnlySpan<AdmissionLimiterSlot> second)
        {
            _first = first;
            _second = second;
        }

        internal ref readonly AdmissionLimiterSlot this[int index]
            => ref (index < _first.Length ? ref _first[index] : ref _second[index - _first.Length]);
    }

    private static bool HasRetainedSlot(SlotView slots, int slotCount)
    {
        for (var index = 0; index < slotCount; index++)
            if (slots[index].RetainOnFailure)
                return true;
        return false;
    }

    private static bool HasMultipleVersionedConcurrencySlots(
        SlotView slots,
        int slotCount)
    {
        var count = 0;
        for (var index = 0; index < slotCount; index++)
        {
            if (slots[index].Limiter is not ResizableConcurrencyState { TracksTargetVersion: true })
                continue;
            if (++count > 1)
                return true;
        }
        return false;
    }
}
