using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.RateLimiting;

namespace SharpLink.Server;

internal static class AdmissionSingleSlot
{
    internal static bool TryAcquirePinnedPartition(
        AdmissionStateKernel owner,
        ResizableConcurrencyState concurrency,
        ref AdmissionPartitionRuntimeGeneration? partition,
        out AdmissionLease? admissionLease)
    {
        var reserved = false;
        try
        {
            reserved = concurrency.TryReservePinnedPartitionPermit();
            if (!reserved)
            {
                admissionLease = null;
                return false;
            }

            // The single admission receipt now owns both the permit and the raw pin.
            admissionLease = new AdmissionLease(owner, concurrency, partition);
            partition = null;
            return true;
        }
        catch
        {
            if (reserved)
            {
                try { concurrency.ReleasePinnedPartitionPermit(); }
                catch { /* Keep the first failure while returning the unpublished pin. */ }
            }
            AdmissionPartitionRuntimeGeneration.ReleasePinPreservingFailure(ref partition);
            throw;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool TryAcquire(
        AdmissionStateKernel owner,
        AdmissionLimiterSlot slot,
        IAdmissionLimiter? suppliedLimiter,
        RateLimitLease? suppliedLease,
        ref AdmissionPartitionRuntimeGeneration? partition,
        out AdmissionLease? admissionLease,
        out AdmissionLimiterSlot failedSlot)
    {
        if (suppliedLease is not null && !ReferenceEquals(slot.Limiter, suppliedLimiter))
        {
            suppliedLease.Dispose();
            throw new InvalidOperationException(
                "The supplied admission limiter is not part of this request.");
        }

        var lease = suppliedLease ?? slot.Limiter.AttemptAcquire(1);
        if (!lease.IsAcquired)
        {
            lease.Dispose();
            admissionLease = null;
            failedSlot = slot;
            return false;
        }

        admissionLease = new AdmissionLease(
            owner,
            lease,
            Interlocked.Exchange(ref partition, null));
        failedSlot = default;
        return true;
    }
}
