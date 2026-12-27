namespace SharpLink.Server;

internal interface IDeferredAdmissionCancellation
{
    void CancelFromDeferredCaller();
}

/// <summary>
/// Owns a reusable System timer and upstream cancellation links for a queued
/// admission wait. Uncanceled instances reset and return to the kernel's
/// bounded pool; canceled or raced instances dispose without reuse.
/// </summary>
internal sealed class SystemAdmissionQueueCancellation : CancellationTokenSource, IDeferredAdmissionCancellation
{
    private static readonly Action<object?> CancelWait = static state => ((SystemAdmissionQueueCancellation)state!).Cancel();

    private CancellationTokenRegistration _caller;
    private CancellationTokenRegistration _drain;
    private ServerCallCancellationState? _deferredCaller;
    private int _deferredRetire;
    private bool _attachedToDeferredCaller;

    internal SystemAdmissionQueueCancellation()
        : base(Timeout.InfiniteTimeSpan, TimeProvider.System)
    {
    }

    internal bool IsDeferredCallerCanceled
        => _deferredCaller is { } deferred && deferred.IsAbandoned;

    internal void Arm(
        TimeSpan delay,
        CancellationToken caller,
        CancellationToken drain,
        ServerCallCancellationState? deferredCaller)
    {
        _deferredRetire = 0;
        _attachedToDeferredCaller = false;
        _deferredCaller = deferredCaller;
        try
        {
            CancelAfter(delay);
            if (deferredCaller is not null)
            {
                if (deferredCaller.TryAttachDeferredAdmissionCancellation(this))
                    _attachedToDeferredCaller = true;
                else
                    Cancel();
            }
            else if (caller.CanBeCanceled)
            {
                _caller = caller.UnsafeRegister(CancelWait, this);
            }

            _drain = drain.UnsafeRegister(CancelWait, this);
        }
        catch
        {
            Release(pool: null);
            throw;
        }
    }

    public void CancelFromDeferredCaller()
    {
        try
        {
            Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            if (Interlocked.Exchange(ref _deferredRetire, 1) == 1)
                Dispose();
        }
    }

    internal void Release(AdmissionStateKernel? pool)
    {
        var deferredCaller = _deferredCaller;
        var attached = _attachedToDeferredCaller;
        _deferredCaller = null;
        _attachedToDeferredCaller = false;

        var canRecycle = true;
        if (attached)
            canRecycle = deferredCaller!.TryDetachDeferredAdmissionCancellation(this);

        _caller.Dispose();
        _caller = default;
        _drain.Dispose();
        _drain = default;

        if (!canRecycle)
        {
            // Deferred caller cancellation claimed this source; coordinate disposal
            // so Dispose() never races with CancelFromDeferredCaller().
            if (Interlocked.Exchange(ref _deferredRetire, 1) == 1)
                Dispose();
            return;
        }

        if (pool is not null && TryReset() && pool.TryReturnQueueCancellation(this))
            return;

        Dispose();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            // Fence both callback owners before disposing the source they cancel.
            _caller.Dispose();
            _drain.Dispose();
        }
        base.Dispose(disposing);
    }
}

internal sealed partial class AdmissionStateKernel
{
    private const int QueueCancellationSlots = 16;
    private SystemAdmissionQueueCancellation?[]? _queueCancellations;

    internal SystemAdmissionQueueCancellation RentQueueCancellation()
    {
        var cache = Volatile.Read(ref _queueCancellations);
        if (cache is not null)
        {
            var first = Environment.CurrentManagedThreadId;
            for (var i = 0; i < cache.Length; i++)
            {
                ref var slot = ref cache[(first + i) & (QueueCancellationSlots - 1)];
                if (Volatile.Read(ref slot) is not null &&
                    Interlocked.Exchange(ref slot, null) is { } cached)
                {
                    return cached;
                }
            }
        }
        return new SystemAdmissionQueueCancellation();
    }

    internal bool TryReturnQueueCancellation(SystemAdmissionQueueCancellation source)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return false;

        var cache = Volatile.Read(ref _queueCancellations);
        if (cache is null)
        {
            var created = new SystemAdmissionQueueCancellation?[QueueCancellationSlots];
            cache = Interlocked.CompareExchange(ref _queueCancellations, created, null) ?? created;
        }

        var first = Environment.CurrentManagedThreadId;
        for (var i = 0; i < cache.Length; i++)
        {
            ref var slot = ref cache[(first + i) & (QueueCancellationSlots - 1)];
            if (Volatile.Read(ref slot) is null &&
                Interlocked.CompareExchange(ref slot, source, null) is null)
            {
                if (Volatile.Read(ref _disposed) != 0 &&
                    ReferenceEquals(Interlocked.CompareExchange(ref slot, null, source), source))
                {
                    return false;
                }
                return true;
            }
        }
        return false;
    }
}
