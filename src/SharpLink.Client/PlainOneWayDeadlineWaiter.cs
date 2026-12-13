using System.Threading.Tasks.Sources;

namespace SharpLink.Client;

/// <summary>
/// One reusable deadline race for a connection's plain OneWay emissions. The slot
/// joins two owners: the caller, and the pump if it accepted the frame. The timer
/// is not armed during serialization or admission.
/// </summary>
internal sealed class PlainOneWayDeadlineWaiter : IFrameFlushCompletion, IValueTaskSource, IDisposable
{
    internal static readonly TimeSpan MinimumTimeout = TimeSpan.FromMilliseconds(1);

    private readonly Lock _gate = new();
    private readonly TimeProvider _clock;
    private readonly ITimer _timer;
    private readonly Action? _releaseSlot;
    private ManualResetValueTaskSourceCore<bool> _result = new() { RunContinuationsAsynchronously = true };
    private Exception? _earlyFailure;
    private RpcDeadline _deadline;
    private RpcDeadline _armedDeadline;
    private bool _waiting;
    private bool _published;
    private bool _emissionObserved;
    private bool _resultConsumed;
    private bool _closed;

    internal PlainOneWayDeadlineWaiter(TimeProvider clock, Action? releaseSlot = null)
    {
        _clock = clock;
        _releaseSlot = releaseSlot;
        // Unlike a per-call timer, this callback may outlive the first caller's context.
        if (ExecutionContext.IsFlowSuppressed())
            _timer = CreateTimer();
        else
        {
            using var flow = ExecutionContext.SuppressFlow();
            _timer = CreateTimer();
        }
    }

    internal bool TryReserve(RpcDeadline deadline, bool skipWaitingSlot = false)
    {
        // The primary slot is shared by simultaneous callers. A visible wait
        // is already owned by both sides; avoid queuing for its completion gate.
        // A missed observation still takes the gate and the same authoritative check.
        if (skipWaitingSlot && Volatile.Read(ref _waiting))
            return false;
        lock (_gate)
        {
            if (_closed || _deadline.HasValue)
                return false;
            _deadline = deadline;
            return true;
        }
    }

    internal ValueTask WaitForAcceptedFrameAsync()
    {
        lock (_gate)
        {
            _waiting = true;
            if (_emissionObserved)
                Publish(_earlyFailure);
            // An earlier arm can stay in place across quick completions. Its callback
            // rechecks the active deadline rather than acting on the previous call.
            else if (!_armedDeadline.HasValue ||
                     !_armedDeadline.IsEarlierOrEqual(_deadline, _clock.GetTimestamp()))
                ArmCurrentDeadline();

            return new ValueTask(this, _result.Version);
        }
    }

    internal void SkipWait(bool frameAccepted)
    {
        lock (_gate)
        {
            if (!frameAccepted)
                _emissionObserved = true; // No queued frame can still hold the slot.
            _resultConsumed = true;
            ReleaseIfFinished();
        }
    }

    void IFrameFlushCompletion.Complete(Exception? exception)
    {
        lock (_gate)
        {
            _emissionObserved = true;
            if (!_published && !_resultConsumed)
            {
                if (_waiting)
                    Publish(exception);
                else
                    _earlyFailure = exception;
            }
            ReleaseIfFinished();
        }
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
            if (!_waiting || _published)
                return;
            if (!_deadline.IsExpired(_clock))
            {
                ArmCurrentDeadline();
                return;
            }

            Publish(new TimeoutException());
        }
    }

    private void Publish(Exception? exception)
    {
        _published = true;
        if (exception is null)
            _result.SetResult(true);
        else
            _result.SetException(exception);
    }

    private void ReleaseIfFinished()
    {
        if (!_emissionObserved || !_resultConsumed)
            return;
        _result.Reset(); // Do not keep the previous caller's continuation on an idle slot.
        _earlyFailure = null;
        _deadline = default;
        _waiting = _published = _emissionObserved = _resultConsumed = false;
        if (_closed)
            _timer.Dispose();
        else
            _releaseSlot?.Invoke();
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
            if (!_deadline.HasValue)
                _timer.Dispose();
        }
    }
}
