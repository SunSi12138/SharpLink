using System.Threading.Tasks.Sources;

namespace SharpLink.Abstractions;

// One generated output pump owns this scope. The source Task remains the unique
// adapter/physical receipt; this owner only shares the deadline and logical wait state.
// Waits are serial. The pump closes the scope after its logical wait has exited;
// Dispose does not cancel, consume, or wait for the physical source.
internal sealed class GeneratedMoveDeadlineScope(
    RpcDeadline deadline,
    TimeProvider timeProvider,
    CancellationToken cancellationToken) : IDisposable, IValueTaskSource, IThreadPoolWorkItem
{
    private enum Control : byte { Pending, Expired, Canceled }

    // A custom provider receives this scope as its timer state. Keep its
    // synchronization separate; the trusted system provider needs no gate object.
    private readonly object? _externalClockGate = ReferenceEquals(timeProvider, TimeProvider.System) ? null : new();
    private object Gate => _externalClockGate ?? this;

    private ITimer? _timer;
    private CancellationTokenRegistration _registration;
    // Only the neutral readiness source is awaited. The control state is
    // sticky for the stream and needs no separate Task to publish it.
    private int _control;
    private bool _closed;
    private ManualResetValueTaskSourceCore<bool> _readiness = new()
    {
        RunContinuationsAsynchronously = true,
    };
    private Action? _sourceContinuation;
    private Action<object?>? _consumerContinuation;
    private object? _consumerState;
    private bool _sourceCallbackPending;
    private bool _readinessConsumed = true;
    private bool _ready;
    private bool _consumerRegistered;
    private bool _coreContinuation;
    private bool _consumerQueued;

    // Per-instance seams for deterministic callback/consumer crossing tests.
    internal Action? BeforeSourceCallbackForTests { get; set; }
    internal Action? AfterSourceReadinessPublishedForTests { get; set; }
    internal Action? AfterSourceCallbackForTests { get; set; }

    internal bool HasPendingSourceCallbackForTests
    {
        get { lock (Gate) return _sourceCallbackPending; }
    }

    internal ValueTask WaitForReadyAsync(Task source)
    {
        if (deadline.IsExpired(timeProvider) || source.IsCompleted)
            return ValueTask.CompletedTask;

        // A pre-existing cancellation precedes timer creation, which may itself
        // advance a custom provider. An already completed source still wins above.
        cancellationToken.ThrowIfCancellationRequested();
        var observeCancellation = EnsureTimer();
        // Arm after this MoveNext, so later-item application callbacks cannot
        // hold up our notification while cancellation unwinds in LIFO order.
        var registration = observeCancellation ? cancellationToken.UnsafeRegister(
            static state => ((GeneratedMoveDeadlineScope)state!).OnCancellation(), this) : default;
        try
        {
            lock (Gate)
            {
                ObjectDisposedException.ThrowIf(_closed, this);
                _registration = registration;
                registration = default;
                if (source.IsCompleted || _control != (int)Control.Pending)
                    return ValueTask.CompletedTask;

                // Task.IsCompleted does not prove that our notification callback has
                // run. Only that callback clears its pending flag. Control is sticky
                // for the stream, so a control wake cannot precede another pending arm.
                if (!_readinessConsumed || _sourceCallbackPending || _consumerQueued ||
                    _consumerContinuation is not null)
                    throw new InvalidOperationException("The previous generated move waiter is still in use.");

                _readiness.Reset();
                _readinessConsumed = false;
                _ready = false;
                _consumerRegistered = false;
                _coreContinuation = false;
                _sourceCallbackPending = true;
                _sourceContinuation ??= OnSourceCompleted;
                source.ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(_sourceContinuation);
                return new ValueTask(this, _readiness.Version);
            }
        }
        finally
        {
            registration.Dispose(); // Dispose only an untransferred registration.
        }
    }

    // Readiness is neutral. Claim at the pump's continuation, preserving the
    // original deadline/source/caller arbitration instead of callback order.
    internal bool Claim(Task source)
    {
        CancellationTokenRegistration registration;
        lock (Gate)
        {
            registration = _registration;
            _registration = default;
        }
        try
        {
            if (source.IsCompleted)
                return ClaimCompletedSource(source);
            if (Volatile.Read(ref _control) == (int)Control.Canceled && !deadline.IsExpired(timeProvider))
                cancellationToken.ThrowIfCancellationRequested();
            return false;
        }
        finally
        {
            registration.Dispose();
        }
    }

    private bool ClaimCompletedSource(Task source)
    {
        if (deadline.IsExpired(timeProvider))
            return false;
        source.GetAwaiter().GetResult();
        return true;
    }

    private bool EnsureTimer()
    {
        try
        {
            lock (Gate)
            {
                ObjectDisposedException.ThrowIf(_closed, this);
                if (_timer is null)
                {
                    _timer = timeProvider.CreateTimer(
                        static state => ((GeneratedMoveDeadlineScope)state!).OnTimer(),
                        this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                    ArmFromAbsoluteDeadline();
                }
                return _control == (int)Control.Pending;
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private void OnCancellation()
    {
        lock (Gate)
        {
            if (!_closed)
                SignalUnderGate(Control.Canceled);
        }
    }

    private void OnTimer()
    {
        lock (Gate)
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
            SignalUnderGate(Control.Expired);
            return;
        }

        var dueTime = remaining > SharpLinkTimer.MaximumDelay ? SharpLinkTimer.MaximumDelay : remaining;
        _timer!.Change(dueTime, Timeout.InfiniteTimeSpan);
        if (deadline.IsExpired(timeProvider))
            SignalUnderGate(Control.Expired);
    }

    private void SignalUnderGate(Control control)
    {
        if (_control != (int)Control.Pending)
            return;
        Volatile.Write(ref _control, (int)control);
        PublishReadinessUnderGate();
    }

    private void OnSourceCompleted()
    {
        var afterCallback = AfterSourceCallbackForTests;
        BeforeSourceCallbackForTests?.Invoke();
        try
        {
            lock (Gate)
            {
                _sourceCallbackPending = false;
                if (_closed)
                    return;
                var afterPublication = AfterSourceReadinessPublishedForTests;
                PublishReadinessUnderGate();
                afterPublication?.Invoke();
            }
        }
        finally
        {
            // Capture before entry; the exit seam must not read a newer item's
            // fields after releasing the publication gate.
            afterCallback?.Invoke();
        }
        // The consumer can already have armed another item after the gate exits.
        // Nothing may access this owner after leaving that publication gate.
    }

    private void PublishReadinessUnderGate()
    {
        if (_readinessConsumed || _ready)
            return;
        _ready = true;
        var coreContinuation = _coreContinuation;
        _readiness.SetResult(true);
        if (coreContinuation)
            return; // A custom context can reenter; no further owner access here.
        QueueConsumerUnderGate();
    }

    private void QueueConsumerUnderGate()
    {
        if (_consumerContinuation is null || _consumerQueued)
            return;
        _consumerQueued = true;
        ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false);
    }

    ValueTaskSourceStatus IValueTaskSource.GetStatus(short token)
    {
        lock (Gate)
            return _readiness.GetStatus(token);
    }

    void IValueTaskSource.GetResult(short token)
    {
        lock (Gate)
        {
            _ = _readiness.GetResult(token);
            if (_readinessConsumed)
                throw new InvalidOperationException("The generated move readiness was already consumed.");
            _readinessConsumed = true;
        }
    }

    void IValueTaskSource.OnCompleted(
        Action<object?> continuation,
        object? state,
        short token,
        ValueTaskSourceOnCompletedFlags flags)
    {
        ArgumentNullException.ThrowIfNull(continuation);
        lock (Gate)
        {
            _ = _readiness.GetStatus(token);
            if (_readinessConsumed || _consumerRegistered)
                throw new InvalidOperationException("The generated move readiness accepts one consumer.");
            _consumerRegistered = true;
            if (flags != ValueTaskSourceOnCompletedFlags.None)
            {
                // Preserve execution/scheduling-context behavior outside the
                // generated pump's ConfigureAwait(false) fast path.
                _coreContinuation = true;
                _readiness.OnCompleted(continuation, state, token, flags);
                return;
            }

            // The core never owns this continuation. SetResult cannot inline the
            // pump or allocate its own delegate scheduling wrapper on this path.
            _consumerContinuation = continuation;
            _consumerState = state;
            if (_ready)
                QueueConsumerUnderGate();
        }
    }

    void IThreadPoolWorkItem.Execute()
    {
        Action<object?> continuation;
        object? state;
        lock (Gate)
        {
            continuation = _consumerContinuation!;
            state = _consumerState;
            _consumerContinuation = null;
            _consumerState = null;
            _consumerQueued = false;
        }
        continuation(state);
        // The continuation may synchronously arm another item. Do not touch this
        // owner's fields again after invoking it.
    }

    public void Dispose()
    {
        ITimer? timer;
        CancellationTokenRegistration registration;
        lock (Gate)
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
