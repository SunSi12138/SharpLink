namespace SharpLink.Server;

/// <summary>
/// Owns a reusable System timer and upstream cancellation links for a queued
/// admission wait. Uncanceled instances reset and return to the kernel's
/// bounded pool; canceled or raced instances dispose without reuse.
/// </summary>
internal sealed class SystemAdmissionQueueCancellation : CancellationTokenSource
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

    internal void CancelFromDeferredCaller()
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
