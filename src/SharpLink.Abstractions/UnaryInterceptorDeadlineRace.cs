using System.Runtime.ExceptionServices;
using System.Threading.Tasks.Sources;

namespace SharpLink.Abstractions;

internal interface IDeadlineClaimSink
{
    void TryClaimDeadline();
}

// An owner for a pending timed or caller-cancellable Client Unary interceptor. The original
// ValueTask has one physical consumer: OnSourceCompleted. Logical readiness
// does not cancel or consume the source. Only a successful logical claim with
// a consumed source and detached registration may reuse this owner.
// Overflow uses the R3 per-call timer and requires synchronous timer drain.
// Expiry, source faults and incomplete timer disposal are one-shot fallbacks.
internal abstract class UnaryInterceptorDeadlineRace : IDisposable, IValueTaskSource, IThreadPoolWorkItem
{
    private static readonly RetainedPool SharedPool = new(TimeProvider.System,
        new UnaryInterceptorDeadlineScheduler(TimeProvider.System));

    private RpcDeadline _deadline;
    private readonly TimeProvider _timeProvider;
    private readonly RetainedPool? _pool;
    private readonly UnaryInterceptorDeadlineScheduler? _scheduler;
    private readonly Lock _gate = new();
    private UnaryInterceptorDeadlineScheduler.Registration _registration;
    private ulong _leaseVersion;
    private ManualResetValueTaskSourceCore<bool> _readiness = new()
    {
        RunContinuationsAsynchronously = true,
    };
    private ITimer? _timer;
    private ExceptionDispatchInfo? _failure;
    private Action<object?>? _directContinuation;
    private object? _directContinuationState;
    private bool _sourceCompleted;
    private bool _ready;
    private bool _canceled;
    private bool _closed;
    private bool _successfulClaim;

    private UnaryInterceptorDeadlineRace(TimeProvider timeProvider, RetainedPool? pool)
    {
        _timeProvider = timeProvider;
        _pool = pool;
        _scheduler = pool?.Scheduler;
    }

    internal static Receipt<T> Rent<T>(ValueTask<T> invocation, RpcDeadline deadline)
        => SharedPool.RentTyped(invocation, deadline);

    // The timer and the bounded pool know only the non-generic owner. Physical
    // consumption never needs a Task bridge or a boxed response. Only the
    // matching closed receipt can be rented again, and only after its source
    // and timer have both released the previous lease.
    internal sealed class Receipt<T> : UnaryInterceptorDeadlineRace, IUnaryResultSource<T>, IUnaryInputObserver<T>
    {
        private Action? _sourceContinuation;
        private ValueTask<T> _source;
        private UnaryFailureInput<T> _failedInput;
        private T _result = default!;
        private IDeadlineClaimSink? _deadlineSink;
        private CancellationToken _cancellationToken;
        private CancellationTokenRegistration _cancellationRegistration;
        private bool _directRegistered;
        private bool _directClaimed;

        internal Receipt(TimeProvider timeProvider, RetainedPool? pool)
            : base(timeProvider, pool) { }

        internal Receipt(ValueTask<T> invocation, RpcDeadline deadline, TimeProvider timeProvider)
            : base(timeProvider, null) => Initialize(invocation, deadline);

        internal void Initialize(ValueTask<T> invocation, RpcDeadline deadline)
        {
            // A popped shared registration may still deliver an old notification.
            // Advance its version and open the new lease under the same gate
            // used by NotifySharedDeadline. Source and fallback timer callbacks
            // still obey the R3 physical-quiescence rule.
            lock (_gate)
            {
                _leaseVersion = unchecked(_leaseVersion + 1);
                _source = invocation;
                _deadline = deadline;
                _directContinuation = null;
                _directContinuationState = null;
                _directRegistered = false;
                _directClaimed = false;
                _sourceCompleted = false;
                _ready = false;
                _canceled = false;
                _closed = false;
                _successfulClaim = false;
                _deadlineSink = null;
                _cancellationToken = default;
                _cancellationRegistration = default;
            }
        }

        private void ObserveSource()
        {
            // Register the sole source observer before arming the timer, just as the
            // previous AsTask bridge did. A source may complete during registration.
            // Do not hold the gate while invoking its potentially user-defined code.
            var source = _source.ConfigureAwait(false).GetAwaiter();
            if (source.IsCompleted)
                OnSourceCompleted();
            else
                source.UnsafeOnCompleted(_sourceContinuation ??= OnSourceCompleted);
        }

        internal ValueTask WaitForReadyAsync()
        {
            ObserveSource();
            return ArmAndWait();
        }

        // Direct IValueTaskSource<T> entry for deadline-only, cancellation-only, or
        // combined deadline+cancellation typed Unary waits without an async wrapper box.
        internal ValueTask<T> StartDirectAsync(IDeadlineClaimSink? deadlineSink, CancellationToken token)
        {
            try
            {
                ObserveSource();
                bool registerCancellation;
                short version;
                lock (_gate)
                {
                    _deadlineSink = deadlineSink;
                    _cancellationToken = token;
                    if (!_ready)
                    {
                        if (_deadline.HasValue && _deadline.IsExpired(_timeProvider))
                            PublishReadinessUnderGate();
                        else if (token.IsCancellationRequested)
                        {
                            _canceled = true;
                            PublishReadinessUnderGate();
                        }
                        else if (_deadline.HasValue)
                            ArmDeadlineUnderGate();
                    }
                    registerCancellation = !_ready && token.CanBeCanceled;
                    version = _readiness.Version;
                }

                if (registerCancellation)
                {
                    var registration = token.UnsafeRegister(static state => ((Receipt<T>)state!).CancelWait(), this);
                    lock (_gate)
                        _cancellationRegistration = registration;
                }
                return new ValueTask<T>(this, version);
            }
            catch
            {
                // The caller has no receipt yet. Retire even a partially armed timer,
                // leaving the physical source with its sole observer.
                Dispose();
                throw;
            }
        }

        // Caller cancellation ends the outer wait, not the physical interceptor.
        // Match Task.WaitAsync: an already completed source wins before a
        // pre-cancelled token; after registration the first publisher wins.
        internal ValueTask WaitForSourceOrCancellationAsync(CancellationToken token,
            out CancellationTokenRegistration registration)
        {
            ObserveSource();
            lock (_gate)
            {
                if (!_ready && token.IsCancellationRequested)
                {
                    _canceled = true;
                    PublishReadinessUnderGate();
                }
                if (_ready)
                {
                    registration = default;
                    return new ValueTask(this, _readiness.Version);
                }
            }

            registration = token.UnsafeRegister(static state => ((Receipt<T>)state!).CancelWait(), this);
            return new ValueTask(this, _readiness.Version);
        }

        private void CancelWait()
        {
            lock (_gate)
            {
                if (!_closed && !_ready)
                {
                    _canceled = true;
                    PublishReadinessUnderGate();
                }
            }
        }

        void IUnaryInputObserver<T>.BindFailure(Action callback, IUnaryResultSource<T> source, short token)
        {
            if (ReferenceEquals(callback, _sourceContinuation))
                _failedInput.Bind(_source, source, token);
        }

        private void OnSourceCompleted()
        {
            // Only this callback may consume/clear the original input. In
            // particular Dispose after a timeout must leave it intact.
            var source = _source;
            _source = default;
            T result = default!;
            ExceptionDispatchInfo? failure = null;
            try
            {
                if (_failedInput.IsBound)
                    result = _failedInput.Consume(out failure);
                else
                    result = source.GetAwaiter().GetResult();
            }
            catch (Exception exception) { failure = ExceptionDispatchInfo.Capture(exception); }

            lock (_gate)
            {
                // Cancellation may have won before the logical waiter resumes.
                // Still consume the late source, but never replace the winner.
                if (_closed || _canceled)
                    return;
                _result = result;
                _failure = failure;
                _sourceCompleted = true;
                PublishReadinessUnderGate();
            }
            // This gate is the source callback's last owner access. A successful
            // consumer may dispose and rent the owner immediately after it exits.
        }

        internal bool TryClaim(out T result, bool canReuse = true)
        {
            if (!TryClaim(out result, canReuse, out var failure))
                return false;
            if (failure is not null)
                failure.Throw();
            return true;
        }

        private bool TryClaim(out T result, bool canReuse, out ExceptionDispatchInfo? failure)
        {
            lock (_gate)
            {
                if (!_sourceCompleted || _deadline.IsExpired(_timeProvider))
                {
                    result = default!;
                    failure = null;
                    return false;
                }

                result = _result;
                failure = _failure;
                _successfulClaim = canReuse && failure is null;
                return true;
            }
        }

        protected override void ClearResult()
        {
            _result = default!;
            _deadlineSink = null;
            _cancellationToken = default;
            _cancellationRegistration = default;
        }

        ValueTaskSourceStatus IValueTaskSource<T>.GetStatus(short token)
        {
            lock (_gate)
            {
                if (_readiness.GetStatus(token) == ValueTaskSourceStatus.Pending)
                    return ValueTaskSourceStatus.Pending;
                if (_deadline.IsExpired(_timeProvider))
                    return ValueTaskSourceStatus.Faulted;
                if (_canceled || _failure?.SourceException is OperationCanceledException)
                    return ValueTaskSourceStatus.Canceled;
                return _failure is null ? ValueTaskSourceStatus.Succeeded : ValueTaskSourceStatus.Faulted;
            }
        }

        void IValueTaskSource<T>.OnCompleted(Action<object?> continuation, object? state,
            short token, ValueTaskSourceOnCompletedFlags flags)
        {
            ArgumentNullException.ThrowIfNull(continuation);
            bool queueNow;
            lock (_gate)
            {
                if (token != _readiness.Version || _directRegistered || _directClaimed)
                    throw new InvalidOperationException("Invalid Unary receipt or duplicate continuation.");
                _directRegistered = true;
                if (flags != ValueTaskSourceOnCompletedFlags.None)
                {
                    _readiness.OnCompleted(continuation, state, token, flags);
                    return;
                }

                _directContinuation = continuation;
                _directContinuationState = state;
                queueNow = _ready;
            }

            if (queueNow)
                ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: true);
        }

        T IValueTaskSource<T>.GetResult(short token) => Consume(token, false, out _);

        protected override void OfferFailure(object state, short token)
            => UnaryFailureInput<T>.Offer(state, this, token);

        T IUnaryResultSource<T>.Consume(short token, out ExceptionDispatchInfo? failure)
            => Consume(token, true, out failure);

        private T Consume(short token, bool forwardFailure, out ExceptionDispatchInfo? failure)
        {
            CancellationTokenRegistration registration;
            IDeadlineClaimSink? deadlineSink;
            CancellationToken cancellationToken;
            bool hasDeadline;
            lock (_gate)
            {
                if (_directClaimed || _directContinuation is not null)
                    throw new InvalidOperationException("The Unary receipt cannot be consumed.");
                _ = _readiness.GetResult(token);
                _directClaimed = true;
                registration = _cancellationRegistration;
                _cancellationRegistration = default;
                deadlineSink = _deadlineSink;
                _deadlineSink = null;
                cancellationToken = _cancellationToken;
                _cancellationToken = default;
                hasDeadline = _deadline.HasValue;
            }

            // A callback already running may still touch this lease. Never block
            // on its exit and never return that owner to the shared stock.
            var detached = registration == default || registration.Unregister();
            try
            {
                if (TryClaim(out var response, detached, out failure))
                {
                    if (!forwardFailure && failure is not null)
                        failure.Throw();
                    return response;
                }
                Exception terminal;
                if (hasDeadline && (_deadline.IsExpired(_timeProvider) || !cancellationToken.IsCancellationRequested))
                {
                    deadlineSink?.TryClaimDeadline();
                    terminal = new SharpLinkException(SharpLinkErrorCode.DeadlineExceeded, "Request deadline exceeded.");
                }
                else
                    terminal = new TaskCanceledException(null, null, cancellationToken);

                if (!forwardFailure)
                    throw terminal;
                // Only a newly synthesized terminal takes its first throw at public
                // consumption. A physical fault above retains its original dispatch.
                failure = ExceptionDispatchInfo.Capture(terminal);
                return default!;
            }
            finally
            {
                Dispose();
            }
        }
    }

    protected abstract void ClearResult();
    protected abstract void OfferFailure(object state, short token);

    private ValueTask ArmAndWait()
    {
        lock (_gate)
        {
            if (!_ready)
                ArmDeadlineUnderGate();
        }
        return new ValueTask(this, _readiness.Version);
    }

    private void ArmDeadlineUnderGate()
    {
        if (_deadline.IsExpired(_timeProvider))
            PublishReadinessUnderGate();
        else if (_scheduler is not null &&
            _scheduler.TryRegister(this, _deadline, _leaseVersion, out _registration))
        {
            // Preserve immediate expiry during timer registration.
            if (_deadline.IsExpired(_timeProvider))
                PublishReadinessUnderGate();
        }
        else
        {
            _timer = _timeProvider.CreateTimer(
                static state => ((UnaryInterceptorDeadlineRace)state!).OnTimer(),
                this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            ArmUnderGate();
        }
    }

    internal void NotifySharedDeadline(ulong lease)
    {
        lock (_gate)
        {
            if (!_closed && lease == _leaseVersion && !_ready)
                PublishReadinessUnderGate();
        }
        // The notification's lease is its only authority; it may have been
        // popped before an earlier successful owner was returned and reused.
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
        if (_directContinuation is not null)
            ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: true);
    }

    void IThreadPoolWorkItem.Execute()
    {
        Action<object?>? continuation;
        object? state;
        lock (_gate)
        {
            continuation = _directContinuation;
            state = _directContinuationState;
            // The direct callback is dispatched once, whether publication or
            // registration arrived first. A timer or cancellation can wake it
            // before the source completes. Offer the claim, never pick a winner
            // here or move the deadline sample outside the observer's context.
            if (state is not null && (!_sourceCompleted || _failure is not null))
                OfferFailure(state, _readiness.Version);
            _directContinuation = null;
            _directContinuationState = null;
        }
        continuation?.Invoke(state);
    }

    public void Dispose()
    {
        ITimer? timer;
        UnaryInterceptorDeadlineScheduler.Registration registration;
        RetainedPool? pool;
        lock (_gate)
        {
            if (_closed)
                return;
            _closed = true;
            // A successful claim proves physical source consumption, and the
            // source callback has released this same gate at its last access.
            // In particular, never retain a deadline loser or an error path.
            pool = _successfulClaim && _sourceCompleted && _readiness.Version != -1 ? _pool : null;
            timer = _timer;
            _timer = null;
            registration = _registration;
            _registration = default;
            ClearResult();
            _directContinuation = null;
            _directContinuationState = null;
            _failure = null;
            _deadline = default;
            // Dispose follows readiness consumption (or a failed start before
            // it was handed out). Serialize core reset with all core accesses,
            // and detach the completed logical continuation even on timeout.
            _readiness.Reset();
        }

        // Unregister before pool publication; a scanner that already popped
        // this entry can only notify the closed lease or fail its version check.
        registration.Unregister(this);

        if (pool is null)
        {
            // A queued timer may still enter this permanently closed owner.
            // Do not wait for it or return this instance to a pool.
            timer?.Dispose();
            return;
        }

        if (timer is not null)
        {
            // Dispose() alone does not exclude already queued timer callbacks.
            // The System timer's DisposeAsync completion is the quiescence
            // receipt. Keep only the synchronous-success case, and never make
            // a successful logical invocation wait for physical timer cleanup.
            var disposal = timer.DisposeAsync();
            if (!disposal.IsCompletedSuccessfully)
            {
                _ = ObserveTimerDisposalAsync(disposal);
                return; // Permanently discard, even after deferred disposal.
            }
            disposal.GetAwaiter().GetResult();
        }

        pool.Return(this);
        // No owner access after publication: another call may already rent it.
    }

    private static async Task ObserveTimerDisposalAsync(ValueTask disposal)
    {
        // The production pool uses TimeProvider.System only. Observe any
        // deferred cleanup receipt without keeping or reusing its old owner.
        try { await disposal.ConfigureAwait(false); }
        catch { }
    }

    // A fixed array is a bounded retention policy, not a limit on concurrency.
    // No queue nodes, thread-static caches, or lock-held pool callbacks.
    internal sealed class RetainedPool(TimeProvider timeProvider,
        UnaryInterceptorDeadlineScheduler? scheduler = null)
    {
        internal const int Capacity = 64;
        internal UnaryInterceptorDeadlineScheduler? Scheduler { get; } = scheduler;
        private readonly UnaryInterceptorDeadlineRace?[] _items = new UnaryInterceptorDeadlineRace?[Capacity];

        internal Receipt<SharpLinkClientInvocationResult> Rent(
            ValueTask<SharpLinkClientInvocationResult> invocation, RpcDeadline deadline)
            => RentTyped(invocation, deadline);

        internal Receipt<T> RentTyped<T>(ValueTask<T> invocation, RpcDeadline deadline)
        {
            var home = Environment.CurrentManagedThreadId & (Capacity - 1);
            for (var offset = 0; offset < Capacity; offset++)
            {
                ref var slot = ref _items[(home + offset) & (Capacity - 1)];
                if (Volatile.Read(ref slot) is Receipt<T> race &&
                    ReferenceEquals(Interlocked.CompareExchange(ref slot, null, race), race))
                {
                    race.Initialize(invocation, deadline);
                    return race;
                }
            }

            var created = new Receipt<T>(timeProvider, this);
            created.Initialize(invocation, deadline);
            return created;
        }

        internal void Return(UnaryInterceptorDeadlineRace race)
        {
            var home = Environment.CurrentManagedThreadId & (Capacity - 1);
            for (var offset = 0; offset < Capacity; offset++)
            {
                ref var slot = ref _items[(home + offset) & (Capacity - 1)];
                if (Volatile.Read(ref slot) is null &&
                    Interlocked.CompareExchange(ref slot, race, null) is null)
                    return;
            }
            // A full stock of other result shapes must not permanently starve a
            // new one. Replace only an idle home slot, never an active lease.
            ref var target = ref _items[home];
            var previous = Volatile.Read(ref target);
            if (previous?.GetType() != race.GetType())
                Interlocked.CompareExchange(ref target, race, previous);
        }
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
