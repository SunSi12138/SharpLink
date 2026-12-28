namespace SharpLink.Runtime;

/// <summary>
/// Owns the one-shot timer and approximate wake/re-arm state for pending-call deadlines.
/// The scheduler never owns pending calls and never removes or completes a table slot.
/// </summary>
internal sealed class PendingDeadlineScheduler : IDisposable
{
    private readonly TimeProvider _timeProvider;
    private readonly Action _scanExpiredDeadlines;
    private readonly ITimer _timer;
    private readonly Lock _gate = new();
    private RpcDeadline _approximateEarliestDeadline;
    private long _revision;
    private bool _hasApproximateEarliestDeadline;
    private bool _armFailed;
    private int _scanRunning;
    private int _disposed;

    internal PendingDeadlineScheduler(
        TimeProvider timeProvider,
        Action scanExpiredDeadlines)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(scanExpiredDeadlines);

        _timeProvider = timeProvider;
        _scanExpiredDeadlines = scanExpiredDeadlines;
        _timer = _timeProvider.CreateTimer(
            static state => ((PendingDeadlineScheduler)state!).RunScan(),
            this,
            Timeout.InfiniteTimeSpan,
            Timeout.InfiniteTimeSpan);
    }

    internal void Observe(RpcDeadline deadline)
    {
        if (ReferenceEquals(_timeProvider, TimeProvider.System))
        {
            // The system clock cannot reenter. Keep a single lock on the common path.
            lock (_gate)
            {
                if (Volatile.Read(ref _disposed) != 0 ||
                    !UpdateHint(deadline, _hasApproximateEarliestDeadline ? TimeProvider.System.GetTimestamp() : 0))
                    return;
            }
        }
        else if (!ObserveCustomClock(deadline))
            return;

        ReconcileTimerWithRepair();
    }

    private bool ObserveCustomClock(RpcDeadline deadline)
    {
        long? sampledRevision = null;
        long now = default;
        while (true)
        {
            lock (_gate)
            {
                if (Volatile.Read(ref _disposed) != 0)
                    return false;

                if (!_hasApproximateEarliestDeadline || sampledRevision == _revision)
                    return UpdateHint(deadline, now);

                sampledRevision = _revision;
            }

            // An application clock can register a different deadline while sampling.
            // Only compare with the hint for which this timestamp was requested.
            now = _timeProvider.GetTimestamp();
        }
    }

    // Called with _gate held. A failed arm leaves even an unchanged hint actionable.
    private bool UpdateHint(in RpcDeadline deadline, long now)
    {
        if (_hasApproximateEarliestDeadline && _approximateEarliestDeadline.IsEarlierOrEqual(deadline, now))
            return _armFailed;

        _approximateEarliestDeadline = deadline;
        _hasApproximateEarliestDeadline = true;
        _revision++;
        return true;
    }

    private void ReconcileTimerWithRepair()
    {
        try { ReconcileTimer(); }
        catch
        {
            // Another registration may already be relying on this wake-up. Change
            // can throw even after disturbing the previous timer. Repair the latest
            // revision once, leaving persistent failures retryable by a later Observe.
            try { ReconcileTimer(); }
            catch
            {
                lock (_gate)
                {
                    _armFailed = true;
                    // An overlapping Change may have armed the timer before this
                    // failure disturbed it. Its return must recheck the wake-up.
                    _revision++;
                }
            }
            throw;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        try
        {
            _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
        catch (ObjectDisposedException)
        {
        }
        catch
        {
            // A failed disable can leave the callback rooted. This is the only
            // disposal attempt, even if the provider reenters Dispose.
            try { _timer.Dispose(); }
            catch { /* Preserve the disable failure. */ }
            throw;
        }
        _timer.Dispose();
    }

    private void RunScan()
    {
        if (Volatile.Read(ref _disposed) != 0 ||
            Interlocked.CompareExchange(ref _scanRunning, 1, 0) != 0)
        {
            return;
        }

        var scanFailed = false;
        try
        {
            lock (_gate)
            {
                if (Volatile.Read(ref _disposed) != 0)
                    return;

                _approximateEarliestDeadline = default;
                _hasApproximateEarliestDeadline = false;
                _revision++;
            }

            if (Volatile.Read(ref _disposed) == 0)
                _scanExpiredDeadlines();
        }
        catch
        {
            scanFailed = true;
            throw;
        }
        finally
        {
            Volatile.Write(ref _scanRunning, 0);
            try { ReconcileTimerWithRepair(); }
            catch when (scanFailed) { /* Preserve the first scan failure. */ }
        }
    }

    private void ReconcileTimer()
    {
        while (Volatile.Read(ref _disposed) == 0)
        {
            RpcDeadline next;
            long revision;
            lock (_gate)
            {
                if (Volatile.Read(ref _disposed) != 0 || !_hasApproximateEarliestDeadline)
                    return;
                next = _approximateEarliestDeadline;
                revision = _revision;
            }

            ArmTimer(next);

            lock (_gate)
            {
                if (Volatile.Read(ref _disposed) != 0 || !_hasApproximateEarliestDeadline)
                    return;
                if (revision == _revision)
                {
                    _armFailed = false;
                    return;
                }
            }
        }
    }

    private void ArmTimer(RpcDeadline deadline)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        var delay = deadline.GetRemaining(_timeProvider);
        // The clock sample itself may have synchronously disposed the table.
        if (Volatile.Read(ref _disposed) != 0)
            return;
        if (delay > SharpLinkTimer.MaximumDelay)
            delay = SharpLinkTimer.MaximumDelay;
        try
        {
            if (!_timer.Change(delay, Timeout.InfiniteTimeSpan) && Volatile.Read(ref _disposed) == 0)
                throw new InvalidOperationException("The pending deadline timer refused to arm.");
        }
        catch (ObjectDisposedException) when (Volatile.Read(ref _disposed) != 0)
        {
        }
    }
}
