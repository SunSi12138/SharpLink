using System.Threading.RateLimiting;

namespace SharpLink.Server;

internal sealed class AdmissionLease : IDisposable
{
    private AdmissionStateKernel? _owner;
    private RateLimitLease? _singleLease;
    // Either the second inline permit or the original wider set.
    private object? _additionalLeases;
    private AdmissionPartitionLease? _partition;

    internal AdmissionLease(
        AdmissionStateKernel owner,
        RateLimitLease singleLease,
        AdmissionPartitionLease? partition)
    {
        _owner = owner;
        _singleLease = singleLease;
        _partition = partition;
        owner.OnLeaseCreated();
    }

    internal AdmissionLease(
        AdmissionStateKernel owner,
        RateLimitLease firstLease,
        RateLimitLease secondLease,
        AdmissionPartitionLease? partition)
    {
        _owner = owner;
        _singleLease = firstLease;
        _additionalLeases = secondLease;
        _partition = partition;
        owner.OnLeaseCreated();
    }

    internal AdmissionLease(
        AdmissionStateKernel owner,
        RateLimitLease?[] leases,
        AdmissionPartitionLease? partition)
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
        var additionalLeases = Interlocked.Exchange(ref _additionalLeases, null);
        if (additionalLeases is RateLimitLease secondLease)
            secondLease.Dispose();
        else if (additionalLeases is RateLimitLease?[] leases)
        {
            for (var index = leases.Length - 1; index >= 0; index--)
                leases[index]?.Dispose();
        }

        Interlocked.Exchange(ref _singleLease, null)?.Dispose();
        try
        {
            Interlocked.Exchange(ref _partition, null)?.Dispose();
        }
        finally
        {
            // Partition cleanup can read a user-supplied clock. A fault cannot
            // keep the owner's final permit counted after it has been released.
            owner.OnLeaseDisposed();
        }
    }
}
