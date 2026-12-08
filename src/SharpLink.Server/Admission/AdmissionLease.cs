using System.Threading.RateLimiting;

namespace SharpLink.Server;

internal sealed class AdmissionLease : IDisposable
{
    private AdmissionStateKernel? _owner;
    // A direct partition reservation carries its limiter here instead of a second lease.
    private object? _singlePermit;
    private RateLimitLease?[]? _leases;
    private AdmissionPartitionLease? _partition;

    internal AdmissionLease(
        AdmissionStateKernel owner,
        RateLimitLease singleLease,
        AdmissionPartitionLease? partition)
        : this(owner, (object)singleLease, partition)
    {
    }

    internal AdmissionLease(
        AdmissionStateKernel owner,
        ResizableConcurrencyState concurrency,
        AdmissionPartitionLease? partition)
        : this(owner, (object)concurrency, partition)
    {
    }

    private AdmissionLease(
        AdmissionStateKernel owner,
        object singlePermit,
        AdmissionPartitionLease? partition)
    {
        _owner = owner;
        _singlePermit = singlePermit;
        _partition = partition;
        owner.OnLeaseCreated();
    }

    internal AdmissionLease(
        AdmissionStateKernel owner,
        RateLimitLease?[] leases,
        AdmissionPartitionLease? partition)
    {
        _owner = owner;
        _leases = leases;
        _partition = partition;
        owner.OnLeaseCreated();
    }

    public void Dispose()
    {
        var owner = Interlocked.Exchange(ref _owner, null);
        if (owner is null)
            return;
        var singlePermit = Interlocked.Exchange(ref _singlePermit, null);
        if (singlePermit is ResizableConcurrencyState concurrency)
            concurrency.ReleasePermit();
        else
            ((RateLimitLease?)singlePermit)?.Dispose();
        var leases = Interlocked.Exchange(ref _leases, null);
        if (leases is not null)
        {
            for (var index = leases.Length - 1; index >= 0; index--)
                leases[index]?.Dispose();
        }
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
