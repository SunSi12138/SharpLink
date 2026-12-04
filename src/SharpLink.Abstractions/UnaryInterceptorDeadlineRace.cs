using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading.Tasks.Sources;

namespace SharpLink.Abstractions;

// A one-shot owner for the pending timed Client Unary interceptor only. The
// original ValueTask has one physical consumer: OnSourceCompleted. Logical
// readiness is a separate notification; it does not cancel or consume the
// source. Keep this owner unpooled until physical callback/retention evidence
// justifies reuse. The production caller selects the system TimeProvider.
internal sealed class UnaryInterceptorDeadlineRace : IDisposable, IValueTaskSource
{
    private readonly RpcDeadline _deadline;
    private readonly TimeProvider _timeProvider;
    private readonly Lock _gate = new();
    private ConfiguredValueTaskAwaitable<SharpLinkClientInvocationResult>.ConfiguredValueTaskAwaiter _source;
    private ManualResetValueTaskSourceCore<bool> _readiness = new()
    {
        RunContinuationsAsynchronously = true,
    };
    private ITimer? _timer;
    private SharpLinkClientInvocationResult _result;
    private Exception? _failure;
    private bool _sourceCompleted;
    private bool _ready;
    private bool _closed;

    internal UnaryInterceptorDeadlineRace(
        ValueTask<SharpLinkClientInvocationResult> invocation,
        RpcDeadline deadline,
        TimeProvider timeProvider)
    {
        _source = invocation.ConfigureAwait(false).GetAwaiter();
        _deadline = deadline;
        _timeProvider = timeProvider;
    }

    internal ValueTask WaitForReadyAsync()
    {
        // Register the sole source observer before arming the timer, just as the
        // previous AsTask bridge did. A source may complete during registration.
        // Do not hold the gate while invoking its potentially user-defined code.
        var source = _source;
        if (source.IsCompleted)
            OnSourceCompleted();
        else
            source.UnsafeOnCompleted(OnSourceCompleted);

        lock (_gate)
        {
            if (!_ready)
            {
                if (_deadline.IsExpired(_timeProvider))
                    PublishReadinessUnderGate();
                else
                {
                    _timer = _timeProvider.CreateTimer(
                        static state => ((UnaryInterceptorDeadlineRace)state!).OnTimer(),
                        this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                    ArmUnderGate();
                }
            }
        }
        return new ValueTask(this, _readiness.Version);
    }

    private void OnSourceCompleted()
    {
        // Only this callback may consume/clear the original awaiter. In
        // particular Dispose after a timeout must leave it intact.
        var source = _source;
        _source = default;
        SharpLinkClientInvocationResult result = default;
        Exception? failure = null;
        try { result = source.GetResult(); }
        catch (Exception exception) { failure = exception; }

        lock (_gate)
        {
            // Still consume a late success, fault or cancellation. Nothing
            // from an abandoned source can revive the logical invocation.
            if (_closed)
                return;
            _result = result;
            _failure = failure;
            _sourceCompleted = true;
            PublishReadinessUnderGate();
        }
    }

    private void OnTimer()
    {
        lock (_gate)
        {
            if (!_closed && !_ready && _timer is not null)
                ArmUnderGate();
        }
    }

    private void ArmUnderGate()
    {
        if (_ready)
            return;
        var remaining = _deadline.GetRemaining(_timeProvider);
        if (remaining == TimeSpan.Zero)
        {
            PublishReadinessUnderGate();
            return;
        }

        var dueTime = remaining > SharpLinkTimer.MaximumDelay ? SharpLinkTimer.MaximumDelay : remaining;
        _timer!.Change(dueTime, Timeout.InfiniteTimeSpan);
        if (_deadline.IsExpired(_timeProvider))
            PublishReadinessUnderGate();
    }

    private void PublishReadinessUnderGate()
    {
        if (_ready)
            return;
        _ready = true;
        // A notification is neutral. The caller claims against the absolute
        // deadline after it resumes; a source fault at expiry cannot win.
        _readiness.SetResult(true);
    }

    internal bool TryClaim(out SharpLinkClientInvocationResult result)
    {
        Exception? failure;
        lock (_gate)
        {
            if (!_sourceCompleted || _deadline.IsExpired(_timeProvider))
            {
                result = default;
                return false;
            }

            result = _result;
            failure = _failure;
        }
        if (failure is not null)
            ExceptionDispatchInfo.Throw(failure);
        return true;
    }

    public void Dispose()
    {
        ITimer? timer;
        lock (_gate)
        {
            if (_closed)
                return;
            _closed = true;
            timer = _timer;
            _timer = null;
            _result = default;
            _failure = null;
            // Dispose follows readiness consumption (or a failed start before
            // it was handed out). All core accesses are serialized under the
            // gate, so a late physical source cannot retain the completed
            // logical continuation through the core's stored state.
            _readiness.Reset();
        }
        // A queued timer may still enter the closed owner. Never recycle
        // this instance. Dispose outside the gate to avoid joining a callback.
        timer?.Dispose();
    }

    ValueTaskSourceStatus IValueTaskSource.GetStatus(short token)
    {
        lock (_gate)
            return _readiness.GetStatus(token);
    }

    void IValueTaskSource.GetResult(short token)
    {
        lock (_gate)
            _ = _readiness.GetResult(token);
    }

    void IValueTaskSource.OnCompleted(Action<object?> continuation, object? state,
        short token, ValueTaskSourceOnCompletedFlags flags)
    {
        lock (_gate)
            _readiness.OnCompleted(continuation, state, token, flags);
    }
}
