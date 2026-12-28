namespace SharpLink.Runtime;

internal sealed partial class PooledAsyncStreamDispatcher<T>
{
    // The generated server wrapper can live longer than a physical rental.
    // Hold its original generation by value, including across registration.
    internal readonly struct Reader(PooledAsyncStreamDispatcher<T> buffer, long generation)
    {
        internal void Start(CancellationToken cancellationToken)
        {
            buffer.AcquireReader(generation);
            try { buffer.GetAsyncEnumerator(cancellationToken); }
            finally { buffer.ReleaseReader(); }
        }

        internal T Current
        {
            get
            {
                buffer.AcquireReader(generation);
                try { return buffer.Current; }
                finally { buffer.ReleaseReader(); }
            }
        }

        internal ValueTask<bool> MoveNextAsync()
        {
            buffer.AcquireReader(generation);
            // If MoveNext suspends, its wait owner pins this generation from
            // before the first suspension until the eventual result is ready.
            try { return buffer.MoveNextAsync(); }
            finally { buffer.ReleaseReader(); }
        }

        internal ValueTask DisposeAsync() => buffer.DisposeCapturedLeaseAsync(generation);
    }

    private void AcquireReader(long generation)
    {
        // Match the count recheck in TryReturnToPool. A plain generation test
        // followed by a read would race the transition back into the pool.
        Interlocked.Increment(ref _consumerOperations);
        if (GetLeaseStatus(generation) == LeaseActive && Volatile.Read(ref _leaseState) == generation)
            return;

        ReleaseReader();
        throw new ObjectDisposedException(typeof(PooledAsyncStreamDispatcher<T>).FullName,
            "The inbound stream reader no longer owns this buffer generation.");
    }

    private void ReleaseReader()
    {
        if (Interlocked.Decrement(ref _consumerOperations) < 0)
            throw new InvalidOperationException("Stream dispatcher consumer lease underflowed.");
        TryReturnToPool();
    }
}
