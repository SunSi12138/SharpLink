using System.Runtime.ExceptionServices;
using System.Threading.RateLimiting;

namespace SharpLink.Server;

internal sealed class AdmissionLease : IDisposable
{
    private AdmissionStateKernel? _owner;
    // The existing single-resource slot carries either a normal lease or a reserved concurrency permit.
    private object? _singleResource;
    // Either the second inline permit or the original wider set; no extra receipt field.
    private object? _additionalLeases;
    private AdmissionPartitionRuntimeGeneration? _partition;

    internal AdmissionLease(
        AdmissionStateKernel owner,
        RateLimitLease singleLease,
        AdmissionPartitionRuntimeGeneration? partition)
    {
        _owner = owner;
        _singleResource = singleLease;
        _partition = partition;
        owner.OnLeaseCreated();
    }

    internal AdmissionLease(
        AdmissionStateKernel owner,
        ResizableConcurrencyState reservedConcurrencyPermit,
        AdmissionPartitionRuntimeGeneration? partition)
    {
        _owner = owner;
        _singleResource = reservedConcurrencyPermit;
        _partition = partition;
        owner.OnLeaseCreated();
    }

    internal AdmissionLease(
        RateLimitLease firstLease,
        RateLimitLease secondLease,
        AdmissionPartitionRuntimeGeneration? partition)
    {
        _singleResource = firstLease;
        _additionalLeases = secondLease;
        _partition = partition;
    }

    internal void PublishInlinePair(AdmissionStateKernel owner)
    {
        _owner = owner;
        owner.OnLeaseCreated();
    }

    internal AdmissionLease(
        AdmissionStateKernel owner,
        RateLimitLease?[] leases,
        AdmissionPartitionRuntimeGeneration? partition)
    {
        _owner = owner;
        _additionalLeases = leases;
        _partition = partition;
        owner.OnLeaseCreated();
    }

    public void Dispose()
    {
        var owner = Interlocked.Exchange(ref _owner, null);
        if (owner is null)
            return;
        var single = Interlocked.Exchange(ref _singleResource, null);
        if (single is ResizableConcurrencyState reservedConcurrencyPermit)
        {
            try
            {
                try
                {
                    reservedConcurrencyPermit.ReleaseReservedPermit();
                }
                catch
                {
                    AdmissionPartitionRuntimeGeneration.ReleasePinPreservingFailure(ref _partition);
                    throw;
                }
                AdmissionPartitionRuntimeGeneration.ReleasePin(ref _partition);
            }
            finally
            {
                owner.OnLeaseDisposed();
            }
            return;
        }
        var additional = Interlocked.Exchange(ref _additionalLeases, null);
        if (additional is RateLimitLease secondLease)
        {
            DisposeInlinePair(owner, (RateLimitLease)single!, secondLease);
            return;
        }
        ((RateLimitLease?)single)?.Dispose();
        if (additional is RateLimitLease?[] leases)
        {
            for (var index = leases.Length - 1; index >= 0; index--)
                leases[index]?.Dispose();
        }
        try
        {
            AdmissionPartitionRuntimeGeneration.ReleasePin(ref _partition);
        }
        finally
        {
            // Partition cleanup can read a user-supplied clock. A fault cannot
            // keep the owner's final permit counted after it has been released.
            owner.OnLeaseDisposed();
        }
    }

    private void DisposeInlinePair(
        AdmissionStateKernel owner,
        RateLimitLease firstLease,
        RateLimitLease secondLease)
    {
        // Release downstream first, but do not leak the upstream grant or
        // the raw pin if a physical return wakes a failing waiter.
        Exception? failure = null;
        try { secondLease.Dispose(); }
        catch (Exception exception) { failure = exception; }
        try { firstLease.Dispose(); }
        catch (Exception exception) { failure ??= exception; }
        try { AdmissionPartitionRuntimeGeneration.ReleasePin(ref _partition); }
        catch (Exception exception) { failure ??= exception; }
        try { owner.OnLeaseDisposed(); }
        catch (Exception exception) { failure ??= exception; }
        if (failure is not null)
            ExceptionDispatchInfo.Throw(failure);
    }
}
