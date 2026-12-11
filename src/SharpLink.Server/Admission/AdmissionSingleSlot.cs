using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.RateLimiting;

namespace SharpLink.Server;

internal static class AdmissionSingleSlot
{
    internal static bool TryAcquireReservedConcurrency(
        AdmissionStateKernel owner,
        ResizableConcurrencyState concurrency,
        ref AdmissionPartitionRuntimeGeneration? partition,
        out AdmissionLease? admissionLease)
    {
        var reserved = false;
        try
        {
            reserved = concurrency.TryReserveImmediatePermit();
            if (!reserved)
            {
                admissionLease = null;
                return false;
            }

            // The single admission receipt now owns the actual permit and the optional raw partition pin.
            admissionLease = new AdmissionLease(owner, concurrency, partition);
            partition = null;
            return true;
        }
        catch
        {
            if (reserved)
            {
                try { concurrency.ReleaseReservedPermit(); }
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

        if (suppliedLease is null && partition is null &&
            slot.Limiter is ResizableConcurrencyState concurrency && concurrency.IsOwnedBy(owner))
        {
            var accepted = TryAcquireReservedConcurrency(owner, concurrency, ref partition, out admissionLease);
            failedSlot = accepted ? default : slot;
            return accepted;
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
