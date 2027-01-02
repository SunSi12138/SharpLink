namespace SharpLink;

// Framework-only callbacks publish terminal state without waiting for user
// cancellation handlers. They must never run application code or block.
internal interface ICallCancellationObserver
{
    void OnCancellation(DeadlineCancellation reason);
}

// Never link a user-visible token directly to a timer or a caller's token.
// CancelAsync publishes cancellation synchronously, then invokes registrations
// off the timer/caller thread. Only a cancellation with callbacks needs a task.
internal sealed class DeadlineCancellation : IDisposable
{
    private const int Deadline = 1, Caller = 2, Stopped = 3, Consumer = 4, CauseMask = 7;
    private const int Disposed = 8, CallbacksDone = 16, Finished = 32, ServiceDetached = 64, ScalarReply = 128;
    private const int SharedSource = 256, OneOwnerDone = 512;
    private int _state;
    private IDisposable? _timer;
    private readonly CancellationTokenRegistration _callerRegistration, _closedRegistration;
    private readonly CancellationToken _caller;
    internal readonly RetryDeadline? Retry;
    private readonly OutputConsumer? _consumer;

    // Only an output with two distinct, cancellable tokens needs a second
    // registration. Neither caller may depend on callbacks on the other.
    private sealed class OutputConsumer(CancellationToken token)
    {
        internal readonly CancellationToken Token = token;
        internal CancellationTokenRegistration Registration;
    }

    private readonly ICallCancellationObserver? _observer;
    private readonly CancellationTokenSource? _wait;
    private ICallbackLease? _callbackLease;

    internal interface ICallbackLease
    {
        void Release();
    }

    // The dispatch still owns Dispose here. Even if callbacks finish during
    // transfer, Release cannot run until Dispose publishes the new owner.
    internal bool HasPendingCallbacks
    {
        get
        {
            // Signal can be suspended between claiming the cause and calling
            // CancelAsync. Use the same decision as Dispose, even in that gap.
            var state = Volatile.Read(ref _state);
            return (state & CauseMask) != 0 && (state & CallbacksDone) == 0;
        }
    }

    internal void HoldService(SharpLinkNode node, ServiceGeneration service, string session,
        bool stream, Func<ValueTask>? cleanup)
    {
        _callbackLease = new ServiceCallbackLease(this, _callbackLease, node, service, session, stream, cleanup);
        Interlocked.Or(ref _state, SharedSource);
    }

    // The execution owns all lease handoffs until this point. A slow physical
    // reply still owns the token and timers, but no longer needs the service
    // after its last application callback has exited.
    internal void DetachService()
    {
        if ((Interlocked.Or(ref _state, ServiceDetached) & CallbacksDone) != 0) ReleaseLease();
    }

    private sealed class ServiceCallbackLease(DeadlineCancellation owner, ICallbackLease? pipeline, SharpLinkNode node,
        ServiceGeneration service, string session, bool stream, Func<ValueTask>? cleanup) : ICallbackLease, IThreadPoolWorkItem
    {
        // The reader can finish publishing a reserved cancellation after the
        // dispatch exits. Even synchronous disposers must run off that reader.
        public void Release() => ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false);

        void IThreadPoolWorkItem.Execute() => _ = ReleaseAsync();

        private async Task ReleaseAsync()
        {
            try
            {
                try
                {
                    if (cleanup != null) await cleanup().ConfigureAwait(false);
                    else
                    {
                        node.ReturnCallback(service, session, stream);
                        NodeTelemetry.Lease(-1);
                    }
                }
                finally { pipeline?.Release(); }
            }
            catch (Exception error)
            {
                try { System.Diagnostics.Trace.TraceError("Service release failed: {0}", error); }
                catch (Exception) { /* A failing listener cannot fault detached cleanup. */ }
            }
            finally { owner.ReleaseSharedSource(); }
        }
    }

    // The call owns this source through setup. A token callback may outlive
    // the interceptor that registered it and even the disposal of the call.
    internal void HoldPipeline(NodePipeline pipeline)
    {
        pipeline.Retain();
        _callbackLease = pipeline;
    }

    private readonly CancellationTokenSource _source = new();
    internal CancellationToken Token => _source.Token;
    // The winning cause is visible even before token callbacks can be published.
    internal bool IsSignalled => (Volatile.Read(ref _state) & CauseMask) != 0;
    internal bool StoppedByOwner => (Volatile.Read(ref _state) & CauseMask) == Stopped;
    internal bool TimedOut => (Volatile.Read(ref _state) & CauseMask) == Deadline;
    internal CancellationToken CallerCancellation => (Volatile.Read(ref _state) & CauseMask) switch
    {
        Caller => _caller,
        Consumer => _consumer!.Token,
        _ => default
    };
    internal CancellationToken WaitToken => (_wait ?? _source).Token;

    internal DeadlineCancellation(TimeSpan remaining, TimeProvider clock, CancellationToken caller,
        CancellationToken closed = default, bool separateWait = false, ICallCancellationObserver? observer = null,
        CancellationToken consumer = default, RetryDeadline? retry = null)
    {
        _caller = caller;
        Retry = retry;
        _observer = observer;
        // Interceptors can register a blocking callback after WaitAsync has
        // started. Keep that waiter's token private to the framework.
        if (separateWait) _wait = new();
        if (remaining > TimeSpan.Zero)
            _timer = clock.CreateTimer(static state => ((DeadlineCancellation)state!).SignalDeadline(),
                this, remaining, Timeout.InfiniteTimeSpan);
        _callerRegistration = caller.UnsafeRegister(static state => ((DeadlineCancellation)state!).SignalCaller(), this);
        if (consumer.CanBeCanceled && consumer != caller)
        {
            _consumer = new(consumer);
            _consumer.Registration = consumer.UnsafeRegister(static state => ((DeadlineCancellation)state!).Signal(Consumer), this);
        }
        _closedRegistration = closed.UnsafeRegister(static state => ((DeadlineCancellation)state!).StopFromPeer(), this);
        if (remaining == TimeSpan.Zero) SignalDeadline();
    }

    // Inbound dispatch owns the unarmed source until Finish. Cancel and
    // disconnect can signal it during either clock callback, but cannot dispose it.
    internal void ArmInbound(in RpcDeadline deadline, TimeProvider clock)
    {
        System.Diagnostics.Debug.Assert(_timer == null);
        var local = deadline;
        ArmEarlier(ref local, clock);
    }

    // Outbound setup still owns the unarmed source until it returns.
    // A synchronous tick or cancellation wins over a later factory failure.
    internal void ArmOutbound(ref RpcDeadline deadline, TimeProvider clock, IDisposable? lifetime = null)
    {
        System.Diagnostics.Debug.Assert(_timer == null);
        // The optional node lease is the bottom of the timer stack. Even
        // cancellation or a factory failure before the first timer leaves it
        // owned by Dispose, alongside any later deadline corrections.
        _timer = lifetime;
        try { ArmEarlier(ref deadline, clock); }
        catch (Exception) when (IsSignalled) { }
    }

    // An outbound writer still owns the request receipt. Finish must join
    // that receipt before disposing these timers, even on cancellation.
    // Keep any earlier timer running instead of postponing its callback.
    internal void ArmEarlier(ref RpcDeadline deadline, TimeProvider clock)
    {
        if (_source.IsCancellationRequested) return;
        var remaining = deadline.GetRemaining(clock);
        if (_source.IsCancellationRequested) return;
        if (remaining <= TimeSpan.Zero) { SignalDeadline(); return; }
        TrackTimer(clock.CreateTimer(static state => ((DeadlineCancellation)state!).SignalDeadline(),
            this, remaining, Timeout.InfiniteTimeSpan));
        if (_source.IsCancellationRequested) return;

        // A custom factory can advance the clock before OR after registering
        // the timer. Changing a timer that already started may postpone its
        // tick. Keep it armed and allow at most one independent correction.
        if (deadline.Source is ForeignParentDeadline parent) parent.Refresh(ref deadline, clock);
        var adjusted = deadline.GetRemaining(clock);
        if (_source.IsCancellationRequested || adjusted >= remaining) return;
        if (adjusted > TimeSpan.Zero)
        {
            var correction = clock.CreateTimer(static state => ((DeadlineCancellation)state!).SignalDeadline(),
                this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            TrackTimer(correction);
            if (_source.IsCancellationRequested) return;
            if (deadline.Source is ForeignParentDeadline updated) updated.Refresh(ref deadline, clock);
            adjusted = deadline.GetRemaining(clock);
            if (_source.IsCancellationRequested) return;
            if (adjusted > TimeSpan.Zero)
            {
                if (!correction.Change(adjusted, Timeout.InfiniteTimeSpan))
                    throw new InvalidOperationException("The deadline timer could not be armed.");
                if (_source.IsCancellationRequested || !deadline.IsExpired(clock)) return;
            }
        }
        SignalDeadline();
    }

    // A correction must never reschedule an existing timer, including
    // either handle from the attempt's initial registration.
    private void TrackTimer(ITimer timer)
    {
        if (_timer == null) _timer = timer;
        else if (ReferenceEquals(_timer, timer) || _timer is DeadlineTimers timers && timers.Contains(timer))
            throw new InvalidOperationException("The deadline timer must be independent.");
        else _timer = new DeadlineTimers(_timer, timer);
    }

    private sealed class DeadlineTimers(IDisposable first, ITimer correction) : IDisposable
    {
        internal bool Contains(ITimer timer) => ReferenceEquals(correction, timer) ||
            ReferenceEquals(first, timer) || first is DeadlineTimers timers && timers.Contains(timer);

        public void Dispose()
        {
            // Unwind in reverse order so no timer outlives the clock lease.
            try { correction.Dispose(); }
            finally { first.Dispose(); }
        }
    }

    // The original token becomes cancelled before it runs its registrations.
    // A later application registration can keep our callback queued indefinitely.
    internal bool CancellationPending =>
        _caller.IsCancellationRequested || _consumer is { Token.IsCancellationRequested: true } || IsSignalled;

    internal void ObserveCallerCancellation()
    {
        if (_caller.IsCancellationRequested) SignalCaller();
        else if (_consumer is { Token.IsCancellationRequested: true }) Signal(Consumer);
    }

    internal void SignalDeadline() => Signal(Deadline);
    internal void SignalCaller()
    {
        if (Volatile.Read(ref _state) is not (0 or Finished or ScalarReply)) return;
        Signal(Retry?.Expired() == true ? Deadline : Caller);
    }
    internal void Stop() => Signal(Stopped);

    // The peer has supplied the complete compressed reply. Its late Cancel,
    // GoAway or disconnect must not interrupt local expansion or consume the
    // signal still needed by the caller, the original deadline or Finish.
    internal bool TryProtectScalarReply()
        => (Interlocked.CompareExchange(ref _state, ScalarReply, 0) & CauseMask) == 0;
    internal void StopFromPeer() => Signal(Stopped, fromPeer: true);

    private void Signal(int cause, bool fromPeer = false)
    {
        var prior = Interlocked.CompareExchange(ref _state, cause, 0);
        if (prior == 0 || (prior == Finished || prior == ScalarReply && !fromPeer) &&
            Interlocked.CompareExchange(ref _state, prior | cause, prior) == prior)
            PublishCancellation();
    }

    // A completed stream or OneWay receipt ignores later protocol
    // cancellations by either ID. Physical work still observes deadlines
    // and disconnection through Signal.
    internal bool TryFinishStream() => Interlocked.CompareExchange(ref _state, Finished, 0) == 0;

    // A stream may need to publish a specific failure under its own lock.
    // Reserve the same decision as Stop, then run callbacks outside that lock.
    // The winner must call PublishCancellation exactly once, even during disposal.
    internal bool TryReserveStop() => Interlocked.CompareExchange(ref _state, Stopped, 0) == 0;

    internal void PublishCancellation()
    {
        var callbacks = _source.CancelAsync();
        _observer?.OnCancellation(this);
        _wait?.Cancel();
        if (callbacks.IsCompletedSuccessfully) CompleteCallbacks();
        else _ = ObserveAsync(callbacks);
    }

    private async Task ObserveAsync(Task callbacks)
    {
        try { await callbacks.ConfigureAwait(false); }
        catch (Exception error)
        {
            System.Diagnostics.Trace.TraceError("RPC cancellation callback failed: {0}", error.GetType().Name);
        }
        finally { CompleteCallbacks(); }
    }

    // Disposing a CTS can discard callbacks queued by CancelAsync. Neither a
    // timer nor a returning RPC should wait for application registrations.
    private void CompleteCallbacks()
    {
        var prior = Interlocked.Or(ref _state, CallbacksDone);
        if ((prior & Disposed) != 0) Release(prior);
        else if ((prior & ServiceDetached) != 0) ReleaseLease();
    }

    public void Dispose()
    {
        var prior = Interlocked.Or(ref _state, Disposed);
        if ((prior & Disposed) != 0) return;
        // Disposed already excludes late ticks. A custom timer must not strand
        // the registrations, the outbound call slot or a disconnect waiter.
        DisposeTimer(_timer);
        _callerRegistration.Unregister();
        _consumer?.Registration.Unregister();
        _closedRegistration.Unregister();
        if ((prior & CauseMask) == 0 || (prior & CallbacksDone) != 0) Release(prior);
    }

    internal static void DisposeTimer(IDisposable? timer)
    {
        try { timer?.Dispose(); }
        catch (Exception error)
        {
            ThreadPool.UnsafeQueueUserWorkItem(static name =>
            {
                try { System.Diagnostics.Trace.TraceError("RPC deadline timer disposal failed: {0}", name); }
                catch (Exception) { /* A failing listener cannot interfere with cleanup. */ }
            }, error.GetType().Name, preferLocal: false);
        }
    }

    private void Release(int state)
    {
        _wait?.Dispose();
        if ((state & SharedSource) != 0) ReleaseSharedSource();
        else _source.Dispose();
        if (_callbackLease != null) ReleaseLease();
    }

    // Both the physical receipt and a deferred service disposal can finish
    // first. Only the second owner may close the application token's handle.
    private void ReleaseSharedSource()
    {
        if ((Interlocked.Or(ref _state, OneOwnerDone) & OneOwnerDone) != 0) _source.Dispose();
    }

    // Dispose can observe CallbacksDone before the callback thread actually
    // schedules detached cleanup. Exactly one of the two may transfer it.
    private void ReleaseLease() => Interlocked.Exchange(ref _callbackLease, null)?.Release();
}
