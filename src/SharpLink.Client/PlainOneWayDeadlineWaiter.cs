using System.Threading.Tasks.Sources;

namespace SharpLink.Client;

/// <summary>
/// One reusable deadline race for a connection's plain OneWay emissions. A timeout
/// releases the caller, not the emission. The slot is reusable only after both
/// the physical completion callback and the awaiter have finished with it.
/// </summary>
internal sealed class PlainOneWayDeadlineWaiter : IValueTaskSource, IDisposable
{
    internal static readonly TimeSpan MinimumTimeout = TimeSpan.FromMilliseconds(1);

    private readonly Lock _gate = new();
    private readonly TimeProvider _clock;
    private readonly ITimer _timer;
    private readonly Action _onEmission;
    private ManualResetValueTaskSourceCore<bool> _result = new() { RunContinuationsAsynchronously = true };
    private Task? _emission;
    private RpcDeadline _deadline;
    private RpcDeadline _armedDeadline;
    private bool _published;
    private bool _emissionObserved;
    private bool _resultConsumed;
    private bool _closed;

    internal PlainOneWayDeadlineWaiter(TimeProvider clock)
    {
        _clock = clock;
        _onEmission = ObserveEmission;
        // Unlike a per-call timer, this callback may outlive the first caller's context.
        if (ExecutionContext.IsFlowSuppressed())
            _timer = CreateTimer();
        else
        {
            using var flow = ExecutionContext.SuppressFlow();
            _timer = CreateTimer();
        }
    }

    internal bool TryWait(Task emission, RpcDeadline deadline, out ValueTask wait)
    {
        lock (_gate)
        {
            if (_closed || _emission is not null)
            {
                wait = default;
                return false;
            }
            if (emission.IsCompleted)
            {
                wait = new ValueTask(emission);
                return true;
            }

            _emission = emission;
            _deadline = deadline;
            // An earlier arm can stay in place across quick completions. Its callback
            // rechecks the active deadline rather than acting on the previous call.
            if (!_armedDeadline.HasValue ||
                !_armedDeadline.IsEarlierOrEqual(deadline, _clock.GetTimestamp()))
            {
                ArmCurrentDeadline();
            }

            wait = new ValueTask(this, _result.Version);
        }

        emission.ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(_onEmission);
        return true;
    }

    private ITimer CreateTimer() => _clock.CreateTimer(
        static state => ((PlainOneWayDeadlineWaiter)state!).OnTimer(),
        this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

    private void ArmCurrentDeadline()
    {
        _armedDeadline = _deadline;
        var remaining = _deadline.GetRemaining(_clock);
        // A positive sub-millisecond remainder truncates to zero on the system
        // timer. Arm one tick out instead of spinning while checking the clock.
        if (remaining > TimeSpan.Zero && remaining < MinimumTimeout)
            remaining = MinimumTimeout;
        _timer.Change(remaining, Timeout.InfiniteTimeSpan);
    }

    private void OnTimer()
    {
        lock (_gate)
        {
            _armedDeadline = default;
            if (_emission is null || _published)
                return;
            if (!_deadline.IsExpired(_clock))
            {
                ArmCurrentDeadline();
                return;
            }

            if (_emission.IsCompleted)
                PublishEmissionResult();
            else
            {
                _published = true;
                _result.SetException(new TimeoutException());
            }
        }
    }

    private void ObserveEmission()
    {
        lock (_gate)
        {
            if (_published)
                _ = _emission!.Exception;
            else
                PublishEmissionResult();

            _emissionObserved = true;
            ReleaseIfFinished();
        }
    }

    private void PublishEmissionResult()
    {
        _published = true;
        try
        {
            _emission!.GetAwaiter().GetResult();
        }
        catch (Exception exception)
        {
            _result.SetException(exception);
            return;
        }
        _result.SetResult(true);
    }

    private void ReleaseIfFinished()
    {
        if (!_emissionObserved || !_resultConsumed)
            return;
        _result.Reset(); // Do not keep the previous caller's continuation on an idle slot.
        _emission = null;
        _deadline = default;
        _published = _emissionObserved = _resultConsumed = false;
        if (_closed)
            _timer.Dispose();
    }

    void IValueTaskSource.GetResult(short token)
    {
        try { _result.GetResult(token); }
        finally
        {
            lock (_gate)
            {
                _resultConsumed = true;
                ReleaseIfFinished();
            }
        }
    }

    ValueTaskSourceStatus IValueTaskSource.GetStatus(short token) => _result.GetStatus(token);

    void IValueTaskSource.OnCompleted(Action<object?> continuation, object? state, short token,
        ValueTaskSourceOnCompletedFlags flags)
        => _result.OnCompleted(continuation, state, token, flags);

    public void Dispose()
    {
        lock (_gate)
        {
            if (_closed)
                return;
            _closed = true;
            // Transport close still owes an active emission its physical result.
            if (_emission is null)
                _timer.Dispose();
        }
    }
}
