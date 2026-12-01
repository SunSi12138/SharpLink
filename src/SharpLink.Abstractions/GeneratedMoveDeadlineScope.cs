namespace SharpLink.Abstractions;

// One generated output pump owns this scope. The source Task remains the unique
// adapter/physical receipt; this owner only shares deadline and wait cancellation.
// Waits are serial. The pump closes the scope after its logical wait has exited;
// Dispose does not cancel, consume, or wait for the physical source.
internal sealed class GeneratedMoveDeadlineScope(
    RpcDeadline deadline,
    TimeProvider timeProvider,
    CancellationToken cancellationToken) : IDisposable
{
    private readonly Lock _gate = new();
    private TaskCompletionSource? _signal;
    private ITimer? _timer;
    private CancellationTokenRegistration _registration;
    private bool _closed;

    internal async ValueTask<bool> WaitAsync(Task source)
    {
        if (deadline.IsExpired(timeProvider))
            return false;
        if (source.IsCompleted)
            return ClaimCompletedSource(source);

        // A pre-existing cancellation precedes timer creation, which may itself
        // advance a custom provider. An already completed source still wins above.
        cancellationToken.ThrowIfCancellationRequested();
        var signal = EnsureSignal();
        await Task.WhenAny(source, signal).ConfigureAwait(false);

        if (source.IsCompleted)
            return ClaimCompletedSource(source);
        if (signal.IsCanceled && !deadline.IsExpired(timeProvider))
            cancellationToken.ThrowIfCancellationRequested();
        return false;
    }

    private bool ClaimCompletedSource(Task source)
    {
        if (deadline.IsExpired(timeProvider))
            return false;
        source.GetAwaiter().GetResult();
        return true;
    }

    private Task EnsureSignal()
    {
        try
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_closed, this);
                if (_signal is not null)
                    return _signal.Task;

                _signal = new(TaskCreationOptions.RunContinuationsAsynchronously);
                _timer = timeProvider.CreateTimer(
                    static state => ((GeneratedMoveDeadlineScope)state!).OnTimer(),
                    this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                ArmFromAbsoluteDeadline();
                if (_signal.Task.IsCompleted)
                    return _signal.Task;
            }

            // Registration may execute the callback synchronously. Publish all
            // callback state first and never dispose a registration under its gate.
            var registration = cancellationToken.UnsafeRegister(
                static (state, token) => ((GeneratedMoveDeadlineScope)state!).OnCancellation(token), this);
            lock (_gate)
            {
                if (!_closed)
                {
                    _registration = registration;
                    return _signal.Task;
                }
            }
            registration.Dispose();
            throw new ObjectDisposedException(nameof(GeneratedMoveDeadlineScope));
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private void OnCancellation(CancellationToken token)
    {
        lock (_gate)
        {
            if (!_closed)
                _signal!.TrySetCanceled(token);
        }
    }

    private void OnTimer()
    {
        lock (_gate)
        {
            if (!_closed && _timer is not null)
                ArmFromAbsoluteDeadline();
        }
    }

    // Called under the same gate used to detach the timer. A late callback can
    // neither rearm a disposed timer nor touch a later stream (this scope is not pooled).
    private void ArmFromAbsoluteDeadline()
    {
        var remaining = deadline.GetRemaining(timeProvider);
        if (remaining == TimeSpan.Zero)
        {
            _signal!.TrySetResult();
            return;
        }

        var dueTime = remaining > SharpLinkTimer.MaximumDelay ? SharpLinkTimer.MaximumDelay : remaining;
        _timer!.Change(dueTime, Timeout.InfiniteTimeSpan);
        if (deadline.IsExpired(timeProvider))
            _signal!.TrySetResult();
    }

    public void Dispose()
    {
        ITimer? timer;
        CancellationTokenRegistration registration;
        lock (_gate)
        {
            if (_closed)
                return;
            _closed = true;
            timer = _timer;
            _timer = null;
            registration = _registration;
            _registration = default;
        }

        try { registration.Dispose(); }
        finally { timer?.Dispose(); }
    }
}
