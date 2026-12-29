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

        internal T Current => buffer.ReadCurrent(generation);

        internal ValueTask<bool> MoveNextAsync()
        {
            buffer.AcquireReader(generation);
            // If MoveNext suspends, its wait owner pins this generation from
            // before the first suspension until the eventual result is ready.
            try { return buffer.MoveNextAsync(); }
            finally { buffer.ReleaseReader(); }
        }

        internal void CloseAdmission()
        {
            // Read the stable, non-pooled route before validating this rental.
            // A delayed generated wrapper must never close a later user's route.
            if (Volatile.Read(ref buffer._dispatchState) is not StreamManager.DispatcherEntry route ||
                !IsSameLeaseGeneration(generation, Volatile.Read(ref buffer._leaseState)))
                return;

            // Neither branch can invoke the codec, release credit or wait for a
            // dispatch. A deferred route remains available to refund late frames.
            if (route is PreAdmissionStreamDispatcher mailbox)
                mailbox.CloseChildAdmission(abandon: false);
            else
                route.Close();
        }

        internal ValueTask DisposeAsync() => buffer.DisposeCapturedLeaseAsync(generation);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private T ReadCurrent(long generation)
    {
        // Only a single atomic snapshot can be validated without pinning.
        // The acquire load of the item must precede the generation recheck:
        // disposal leaves Active before clearing Current or publishing a new
        // rental, so a snapshot from either transition cannot escape.
        if (GetLeaseStatus(generation) != LeaseActive || Volatile.Read(ref _leaseState) != generation)
            ThrowStaleReader();

        T snapshot;
        if (!typeof(T).IsValueType)
        {
            var item = Volatile.Read(ref Unsafe.As<T?, object?>(ref _current));
            snapshot = Unsafe.As<object?, T>(ref item);
        }
        else if (UsesCurrentWord)
        {
            snapshot = Current;
        }
        else if (typeof(T).IsPrimitive && Unsafe.SizeOf<T>() == sizeof(long) && IntPtr.Size == sizeof(long))
        {
            var item = Volatile.Read(ref Unsafe.As<T?, long>(ref _current));
            snapshot = Unsafe.As<long, T>(ref item);
        }
        else
        {
            AcquireReader(generation);
            try
            {
                InvokeTestHook(10);
                return Current;
            }
            finally { ReleaseReader(); }
        }

        if (Volatile.Read(ref _leaseState) != generation)
            ThrowStaleReader();
        return snapshot;
    }

    private void AcquireReader(long generation)
    {
        // Match the count recheck in TryReturnToPool. A plain generation test
        // followed by a read would race the transition back into the pool.
        Interlocked.Increment(ref _consumerOperations);
        if (GetLeaseStatus(generation) == LeaseActive && Volatile.Read(ref _leaseState) == generation)
            return;

        ReleaseReader();
        ThrowStaleReader();
    }

    [DoesNotReturn]
    private static void ThrowStaleReader()
        => throw new ObjectDisposedException(typeof(PooledAsyncStreamDispatcher<T>).FullName,
            "The inbound stream reader no longer owns this buffer generation.");

    private void ReleaseReader()
    {
        if (Interlocked.Decrement(ref _consumerOperations) < 0)
            throw new InvalidOperationException("Stream dispatcher consumer lease underflowed.");
        TryReturnToPool();
    }
}
