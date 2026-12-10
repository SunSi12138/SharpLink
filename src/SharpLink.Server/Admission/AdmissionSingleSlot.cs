using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.RateLimiting;

namespace SharpLink.Server;

internal static class AdmissionSingleSlot
{
    internal static bool TryAcquirePinnedPartition(
        AdmissionStateKernel owner,
        AdmissionLimiterSlot slot,
        ref AdmissionPartitionRuntimeGeneration? partition,
        out AdmissionLease? admissionLease)
    {
        RateLimitLease? physical = null;
        try
        {
            physical = slot.Limiter.AttemptAcquire(1);
            if (!physical.IsAcquired)
            {
                physical.Dispose();
                admissionLease = null;
                return false;
            }

            // Construct the new owner before transferring the raw pin out of the caller.
            admissionLease = new AdmissionLease(owner, physical, partition);
            partition = null;
            return true;
        }
        catch
        {
            if (physical is { IsAcquired: true })
            {
                try { physical.Dispose(); }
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
