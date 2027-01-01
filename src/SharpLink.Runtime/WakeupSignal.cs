using System;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks.Sources;

namespace SharpLink.Runtime;

/// <summary>
/// Reusable zero-allocation wakeup for the send-pump loop. The entire producer/pump readiness
/// protocol lives in one atomic state word <see cref="_state"/>: <c>0</c> = idle, <c>1</c> = a
/// signal latched before any arm was published, bit 1 marks a timed arm, bit 2 selects the
/// configured pump source, and bits 3+ carry the waiter generation. The marks remain
/// orthogonal to the generation and cannot alias a later arm.
/// </summary>
/// <remarks>
/// A timed wait does not introduce a second readiness authority. The deadline timer races to
/// claim the same arm token as a producer signal and completes that arm with <c>false</c> when it
/// wins. Producer signals complete with <c>true</c>. A timer is owned by its specific generation,
/// so a stale callback can never complete a later arm. The configured pump source
/// queues its own work item, including when completion wins before registration.
/// </remarks>
internal sealed partial class WakeupSignal : IValueTaskSource<bool>, IThreadPoolWorkItem
{
    private const long Idle = 0;
    private const long Latched = 1;
    private const long DeadlineBit = 2;
    private const long PumpSourceBit = 4;
    private const int GenerationShift = 3;

    [StructLayout(LayoutKind.Explicit, Size = 64)]
    internal struct CacheLinePad;

    private ManualResetValueTaskSourceCore<bool> _core;
    private readonly PumpSource _pump = new();
    private long _generation;
    private DeadlineArm? _deadline;
    private ImmediatePumpDeadline? _immediatePumpDeadline;
    private Action<object?>? _pumpContinuation;
    private object? _pumpContinuationState;
    internal readonly CacheLinePad _padStateBefore = default;
    private long _state;
    internal readonly CacheLinePad _padStateAfter = default;

    internal WakeupSignal()
    {
        _core = new ManualResetValueTaskSourceCore<bool>
        {
            RunContinuationsAsynchronously = true,
        };
    }

    // Lets the race tests hold a queued immediate deadline across a producer win and rearm.
    internal WakeupSignal(Action<IThreadPoolWorkItem> enqueueImmediateForTests) : this()
        => _immediatePumpDeadline = new(this, enqueueImmediateForTests);

    /// <summary>
    /// Test-only seam invoked on the latch path before the latch bit is written. Lets
    /// WakeupSignalTests deterministically park a writer in the crossing window where an arm
    /// is published after the writer observed the idle state.
    /// </summary>
    internal Action? BeforeLatchWrite { get; set; }

    // A point-in-time observation for the idle/wake benchmark. A continuation can be
    // published before OnCompleted returns; this does not change the signal protocol.
    internal bool HasPendingIdleWait
    {
        get
        {
            var arm = Volatile.Read(ref _state);
            return arm > Latched && (arm & (Latched | DeadlineBit)) == 0
                && ((arm & PumpSourceBit) != 0 ? _pump.IsRegistered : Volatile.Read(ref _pumpContinuation) is not null)
                && arm == Volatile.Read(ref _state);
        }
    }

    internal ValueTask<bool> WaitAsync()
    {
        _core.Reset();
        var arm = ++_generation << GenerationShift;
        var prev = Interlocked.Exchange(ref _state, arm);
        if (prev == Latched &&
            Interlocked.CompareExchange(ref _state, Idle, arm) == arm)
        {
            _core.SetResult(true);
        }
        return new ValueTask<bool>(this, _core.Version);
    }

    // Only the send pump uses this source, via ConfigureAwait(false). Keep the
    // general ValueTask paths on Core for context-aware consumers.
    internal ValueTask<bool> WaitForPumpAsync() => WaitForPumpAsync(preferLocal: false);

    internal ValueTask<bool> WaitForPumpAsync(bool preferLocal)
    {
        var wait = _pump.Reset(preferLocal);
        var arm = (++_generation << GenerationShift) | PumpSourceBit;
        var prev = Interlocked.Exchange(ref _state, arm);
        if (prev == Latched &&
            Interlocked.CompareExchange(ref _state, Idle, arm) == arm)
            _pump.Complete(signalled: true);
        return wait;
    }

    /// <summary>
    /// Discards a latched signal that the single consumer has already accounted for by
    /// inspecting/draining its mailbox. The caller must re-check mailbox visibility after this
    /// call before arming a wait: a producer crossing this CAS may have published new data while
    /// its signal is being coalesced with the old latch.
    /// </summary>
    internal void ConsumeLatched()
        => Interlocked.CompareExchange(ref _state, Idle, Latched);

    /// <summary>
    /// Waits for a producer signal or for <paramref name="timeout"/> to expire. Both outcomes
    /// claim the same arm: <c>true</c> means producer data/stop/fault was signalled and
    /// <c>false</c> means the deadline won. The caller must await the returned value task before
    /// arming another wait.
    /// </summary>
    internal ValueTask<bool> WaitAsync(TimeProvider timeProvider, TimeSpan timeout)
        => WaitWithDeadline(timeProvider, timeout, usePumpSource: false);

    internal ValueTask<bool> WaitForPumpAsync(TimeProvider timeProvider, TimeSpan timeout)
        => WaitWithDeadline(timeProvider, timeout, usePumpSource: true);

    private ValueTask<bool> WaitWithDeadline(TimeProvider timeProvider, TimeSpan timeout, bool usePumpSource)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        if (timeout < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(timeout));

        var wait = usePumpSource ? _pump.Reset() : ResetCore();
        var arm = (++_generation << GenerationShift) | DeadlineBit | (usePumpSource ? PumpSourceBit : 0);
        // The system timer truncates sub-millisecond due times to zero. Preserve the
        // asynchronous race without creating a one-shot timer for this pump-only case.
        // Other providers may support finer timers and keep their own scheduling.
        var immediate = usePumpSource && timeout.Ticks < TimeSpan.TicksPerMillisecond
            && ReferenceEquals(timeProvider, TimeProvider.System);
        var deadline = immediate ? null : new DeadlineArm(this, timeProvider, timeout, arm);
        if (deadline is not null)
            Volatile.Write(ref _deadline, deadline);

        var prev = Interlocked.Exchange(ref _state, arm);
        if (prev == Latched &&
            Interlocked.CompareExchange(ref _state, Idle, arm) == arm)
        {
            CompleteSignal(arm);
        }

        // Schedule only after the state token is visible. A producer that wins first
        // either cancels the timer or makes the immediate deadline's arm unclaimable.
        if (deadline is not null)
            deadline.Start();
        else if (Volatile.Read(ref _state) == arm)
            (_immediatePumpDeadline ??= new(this)).Schedule(arm);
        return wait;
    }

    private ValueTask<bool> ResetCore()
    {
        _core.Reset();
        return new ValueTask<bool>(this, _core.Version);
    }

    internal void SignalAfterQueued()
    {
        // Fast path for post-Channel.TryWrite producers: TryWrite already executed a full
        // barrier, and ConsumeLatched always rechecks both queues before arming a wait.
        // Skipping Interlocked.Or when already latched avoids contending on _state across
        // concurrent producers while the pump is actively draining.
        var s = Volatile.Read(ref _state);
        if (s == Latched && BeforeLatchWrite is null)
            return;
        SignalSlow(s);
    }

    internal void Signal()
        => SignalSlow(Volatile.Read(ref _state));

    private void SignalSlow(long s)
    {
        // Fast path: claim the live arm without touching the latch. Untimed arms never read
        // deadline ownership state after the claim, keeping the common idle/wake path identical
        // to the original zero-allocation signal protocol apart from the timed-bit test.
        if (s > Latched &&
            Interlocked.CompareExchange(ref _state, Idle, s) == s)
        {
            CompleteSignal(s & ~Latched);
            return;
        }

        // No claimable arm (idle, already latched, or lost the claim race): latch. Bit 0 is
        // reserved for the latch mark, so OR-ing it onto an arm preserves both its generation
        // and timed mark. The re-check loop claims any arm the latch lands on, covering the
        // signal/arm publication crossing without leaving stale state for the next generation.
        BeforeLatchWrite?.Invoke();
        Interlocked.Or(ref _state, Latched);
        while (true)
        {
            var t = Volatile.Read(ref _state);
            if (t <= Latched)
                return;
            if (Interlocked.CompareExchange(ref _state, Idle, t) == t)
            {
                CompleteSignal(t & ~Latched);
                return;
            }
        }
    }

    private void CompleteSignal(long arm)
    {
        // The claimed generation, not a mutable mode flag, selects the source.
        // No owner fields may be accessed after publishing the result.
        if ((arm & (PumpSourceBit | DeadlineBit)) == PumpSourceBit)
        {
            _pump.Complete(signalled: true);
            return;
        }
        if ((arm & DeadlineBit) != 0)
            CompleteTimedSignal(arm);
        else
            _core.SetResult(true);
    }

    internal bool IsPumpTimerDisposalFailure(Exception error)
        => ReferenceEquals(_pump.Failure?.SourceException, error);

    private void CompleteTimedSignal(long arm)
    {
        var deadline = Volatile.Read(ref _deadline);
        if (deadline is not null && deadline.ArmToken == arm &&
            Interlocked.CompareExchange(ref _deadline, null, deadline) == deadline)
        {
            try
            {
                deadline.Cancel();
            }
            catch (Exception error)
            {
                // The producer may already have transferred a frame to the queue.
                // A custom timer's disposal failure belongs to the claimed wait.
                if ((arm & PumpSourceBit) != 0)
                    _pump.Fail(error);
                else
                    _core.SetException(error);
                return;
            }
        }
        PublishResult(arm, signalled: true);
    }

    private void OnDeadline(long arm, DeadlineArm deadline)
    {
        if (Interlocked.CompareExchange(ref _state, Idle, arm) != arm)
            return;

        _ = Interlocked.CompareExchange(ref _deadline, null, deadline);
        PublishResult(arm, signalled: false);
        // A custom Dispose may depend on this batch making progress. Only
        // touch the expired generation after publishing its result.
        deadline.Cancel();
    }

    private void PublishResult(long arm, bool signalled)
    {
        if ((arm & PumpSourceBit) != 0)
            _pump.Complete(signalled);
        else
            _core.SetResult(signalled);
    }

    bool IValueTaskSource<bool>.GetResult(short token) => _core.GetResult(token);

    ValueTaskSourceStatus IValueTaskSource<bool>.GetStatus(short token) => _core.GetStatus(token);

    void IValueTaskSource<bool>.OnCompleted(
        Action<object?> continuation,
        object? state,
        short token,
        ValueTaskSourceOnCompletedFlags flags)
    {
        if (flags != ValueTaskSourceOnCompletedFlags.None)
        {
            // Non-pump consumers retain the normal execution/scheduling-context contract.
            _core.RunContinuationsAsynchronously = true;
            _core.OnCompleted(continuation, state, token, flags);
            return;
        }

        // Only this framework trampoline can run inline. The actual pump is always
        // queued, using the same global-queue preference as Channel's AsyncOperation.
        // A local LIFO wake can repeatedly overtake sibling RPC continuations and
        // flush each request before the rest of the ready batch has been enqueued.
        _pumpContinuation = continuation;
        _pumpContinuationState = state;
        _core.RunContinuationsAsynchronously = false;
        _core.OnCompleted(
            static owner => ThreadPool.UnsafeQueueUserWorkItem((WakeupSignal)owner!, preferLocal: false),
            this,
            token,
            ValueTaskSourceOnCompletedFlags.None);
    }

    void IThreadPoolWorkItem.Execute()
    {
        // Clear before invoking: the continuation may consume this wait and arm the
        // next generation synchronously, which must not be overwritten on return.
        var continuation = _pumpContinuation!;
        var state = _pumpContinuationState;
        _pumpContinuation = null;
        _pumpContinuationState = null;
        continuation(state);
    }

    // One retained work item for the configured pump, which consumes one arm at a time.
    // The winning arm CAS in WakeupSignal still determines the outcome. Publish it in
    // the phase itself so a consumer can safely rearm after observing it.
    private sealed class PumpSource : IValueTaskSource<bool>, IThreadPoolWorkItem
    {
        private const int Pending = 0;
        private const int Registered = 1;
        private const int Signalled = 2;
        private const int DeadlineReached = 3;
        private const int Failed = 4;

        private short _version;
        private bool _preferLocal;
        private int _phase;
        private Action<object?>? _continuation;
        private object? _continuationState;

        internal ExceptionDispatchInfo? Failure { get; private set; }
        internal bool IsRegistered => Volatile.Read(ref _phase) == Registered;

        internal ValueTask<bool> Reset(bool preferLocal = false)
        {
            // The single consumer must consume the previous wait before rearming.
            // Execute clears the fields before invoking that consumer.
            unchecked { _version++; }
            _preferLocal = preferLocal;
            Failure = null;
            Volatile.Write(ref _phase, Pending);
            return new ValueTask<bool>(this, _version);
        }

        internal void Complete(bool signalled)
            => Publish(signalled ? Signalled : DeadlineReached);

        internal void Fail(Exception error)
        {
            RecordFailure(error);
            Publish(Failed);
        }

        internal void RecordFailure(Exception error)
            => Failure = ExceptionDispatchInfo.Capture(error);

        private void Publish(int phase)
        {
            // The exchange is the result publication. If there is no registered
            // continuation, a synchronous consumer may rearm immediately, so
            // only the returned local phase may be inspected after publication.
            var preferLocal = _preferLocal;
            if (Interlocked.Exchange(ref _phase, phase) == Registered)
                ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal);
        }

        ValueTaskSourceStatus IValueTaskSource<bool>.GetStatus(short token)
        {
            ValidateToken(token);
            var phase = Volatile.Read(ref _phase);
            if (phase == Failed)
                return Failure!.SourceException is OperationCanceledException
                    ? ValueTaskSourceStatus.Canceled
                    : ValueTaskSourceStatus.Faulted;
            return phase >= Signalled ? ValueTaskSourceStatus.Succeeded : ValueTaskSourceStatus.Pending;
        }

        bool IValueTaskSource<bool>.GetResult(short token)
        {
            ValidateToken(token);
            var phase = Volatile.Read(ref _phase);
            if (phase < Signalled)
                throw new InvalidOperationException("Pump wake has not completed.");
            if (phase == Failed)
                Failure!.Throw();
            return phase == Signalled;
        }

        void IValueTaskSource<bool>.OnCompleted(Action<object?> continuation, object? state,
            short token, ValueTaskSourceOnCompletedFlags flags)
        {
            ValidateToken(token);
            ArgumentNullException.ThrowIfNull(continuation);
            // The production caller is the internal configured unsafe pump await.
            // Context/scheduler-aware callers must use the ordinary Core source.
            if (flags != ValueTaskSourceOnCompletedFlags.None)
                throw new InvalidOperationException("Pump wake requires a configured unsafe await.");
            if (Volatile.Read(ref _phase) == Registered)
                throw new InvalidOperationException("Pump wake already has a continuation.");

            _continuation = continuation;
            _continuationState = state;
            // Either this CAS registers before Complete or it observes completion.
            // The winning side queues the retained work item, never a wrapper.
            var preferLocal = _preferLocal;
            if (Interlocked.CompareExchange(ref _phase, Registered, Pending) >= Signalled)
                ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal);
            // A queued continuation can already consume and rearm this source.
        }

        void IThreadPoolWorkItem.Execute()
        {
            var continuation = _continuation!;
            var state = _continuationState;
            _continuation = null;
            _continuationState = null;
            continuation(state);
            // No source access after the single consumer can rearm.
        }

        private void ValidateToken(short token)
        {
            if (token != _version)
                throw new InvalidOperationException("Pump wake token is no longer valid.");
        }
    }

    private sealed class ImmediatePumpDeadline(
        WakeupSignal owner, Action<IThreadPoolWorkItem>? enqueueForTests = null) : IThreadPoolWorkItem
    {
        private long _queuedArm;

        internal void Schedule(long arm)
        {
            // Only the pump schedules. A pending item may carry a newer arm only
            // after that arm has independently requested an immediate deadline.
            if (Interlocked.Exchange(ref _queuedArm, arm) != Idle)
                return;
            if (enqueueForTests is null)
                ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false);
            else
                enqueueForTests(this);
        }

        void IThreadPoolWorkItem.Execute()
        {
            // Release the queue slot before the consumer can rearm. An old item
            // cannot claim an idle, untimed, or real-timer generation.
            var arm = Interlocked.Exchange(ref _queuedArm, Idle);
            if (Interlocked.CompareExchange(ref owner._state, Idle, arm) == arm)
                owner._pump.Complete(signalled: false);
        }
    }

    private sealed class DeadlineArm
    {
        private readonly WakeupSignal _owner;
        private readonly TimeProvider _timeProvider;
        private readonly TimeSpan _timeout;
        private ITimer? _timer;
        private int _cancelled;

        internal DeadlineArm(
            WakeupSignal owner,
            TimeProvider timeProvider,
            TimeSpan timeout,
            long armToken)
        {
            _owner = owner;
            _timeProvider = timeProvider;
            _timeout = timeout;
            ArmToken = armToken;
        }

        internal long ArmToken { get; }

        internal void Start()
        {
            if (Volatile.Read(ref _cancelled) != 0)
                return;

            // Create disabled first. Cancellation may race before or after publication; the
            // second cancelled check and atomic timer exchange close both windows without a
            // monitor on the timed wake path.
            var timer = _timeProvider.CreateTimer(
                static state => ((DeadlineArm)state!).Fire(),
                this,
                Timeout.InfiniteTimeSpan,
                Timeout.InfiniteTimeSpan);
            if (Interlocked.CompareExchange(ref _timer, timer, null) is not null)
            {
                timer.Dispose();
                throw new InvalidOperationException("deadline timer was already published");
            }

            if (Volatile.Read(ref _cancelled) != 0)
            {
                if (Interlocked.CompareExchange(ref _timer, null, timer) == timer)
                {
                    // A signal can claim the arm inside CreateTimer. The wait
                    // has not yet escaped Start, so preserve this synchronous
                    // failure for shutdown without publishing the signal twice.
                    try { timer.Dispose(); }
                    catch (Exception error) when ((ArmToken & PumpSourceBit) != 0)
                    {
                        _owner._pump.RecordFailure(error);
                        throw;
                    }
                }
                return;
            }

            try
            {
                _ = timer.Change(_timeout, Timeout.InfiniteTimeSpan);
            }
            catch (ObjectDisposedException) when (Volatile.Read(ref _cancelled) != 0)
            {
                // A producer claimed and disposed this arm after the second cancellation
                // check but before Change(). That producer is already the authoritative winner.
            }
        }

        internal void Cancel()
        {
            if (Interlocked.Exchange(ref _cancelled, 1) != 0)
                return;
            Interlocked.Exchange(ref _timer, null)?.Dispose();
        }

        private void Fire() => _owner.OnDeadline(ArmToken, this);
    }
}
