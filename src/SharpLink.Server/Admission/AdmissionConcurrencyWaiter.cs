using System.Threading.RateLimiting;
using System.Threading.Tasks.Sources;

namespace SharpLink.Server;

internal sealed partial class ResizableConcurrencyState
{
    private const int RetainedAdmissionWaiterLimit = 16;
    private AdmissionWaiter? _retainedAdmissionWaiters;
    private int _retainedAdmissionWaiterCount;

    internal Action? BeforeWaiterRegistrationForTests { get; set; }

    internal int RetainedAdmissionWaitersForTests
    {
        get
        {
            lock (_gate)
                return _retainedAdmissionWaiterCount;
        }
    }

    private IReceiptWaiter RentWaiterLocked(
        CancellationToken token,
        bool captureTargetVersion,
        bool forAdmission,
        bool useReservedSentinel = false)
    {
        IReceiptWaiter waiter;
        if (!forAdmission)
        {
            // Preserve the RateLimiter entry's Task-backed completion.
            waiter = new TaskWaiter(this);
        }
        else if (_retainedAdmissionWaiters is { } retained)
        {
            _retainedAdmissionWaiters = (AdmissionWaiter?)retained.State.Next;
            _retainedAdmissionWaiterCount--;
            retained.State.Next = null;
            waiter = retained;
        }
        else
        {
            waiter = new AdmissionWaiter(this);
        }

        waiter.State.Begin(token, captureTargetVersion, useReservedSentinel);
        return waiter;
    }

    private ValueTask<RateLimitLease> RegisterWaiter(IReceiptWaiter waiter)
    {
        InstallCancellation(waiter);
        return waiter.Receipt;
    }

    private void InstallCancellation(IWaiter waiter)
    {
        var token = waiter.State.CancellationToken;
        if (token.CanBeCanceled)
        {
            BeforeWaiterRegistrationForTests?.Invoke();
            var registration = token.UnsafeRegister(
                static state =>
                {
                    var target = (IWaiter)state!;
                    target.State.Owner.CancelWaiter(target);
                },
                waiter);
            waiter.State.InstallRegistration(registration);
        }
    }

    // The single-slot publisher is itself the FIFO node. It needs the same
    // cancellation fencing as other waiters but no intermediate lease receipt.
    internal RateLimitLease? TryAcquireOrQueueReserved(
        IReservedWaiter waiter, CancellationToken token, out Exception? registrationFailure, out bool drained)
    {
        registrationFailure = null;
        drained = false;
        System.Diagnostics.Debug.Assert(_targetVersionOwner is not null);
        lock (_gate)
        {
            if (_disposed != 0)
                return FailedLease.Instance;
            if (TryReserveImmediatePermitLocked())
                return ReservedPermitLease.Instance;

            if (waiter.NativeDeadline is { HasValue: true } deadline)
            {
                var deadlines = _reservedDeadlines ??= new ReservedDeadlines(this);
                if (OwnerKernel.IsDraining)
                {
                    // Match the drain callback so an already canceled caller still wins.
                    drained = true;
                    return null;
                }
                deadlines.RegisterLocked(deadline);
            }
            waiter.State = new WaiterState(this);
            waiter.State.Begin(token, captureTargetVersion: false, useReservedSentinel: true);
            EnqueueWaiterLocked(waiter);
        }

        try
        {
            if (token.CanBeCanceled)
                InstallCancellation(waiter);
            else
                BeforeWaiterRegistrationForTests?.Invoke();
        }
        catch (Exception exception)
        {
            // A simultaneous grant may already own publication. In that case
            // the installer must join it before unwinding the reserved permit.
            registrationFailure = exception;
            CancelWaiter(waiter);
        }
        return null;
    }

    private void TryRetain(AdmissionWaiter waiter)
    {
        // Completing a wait must not contend with new acquisitions just to cache its receipt.
        if (!_gate.TryEnter())
            return;
        try
        {
            if (_disposed != 0 || _retainedAdmissionWaiterCount == RetainedAdmissionWaiterLimit)
                return;
            waiter.ResetForRetention();
            waiter.State.Next = _retainedAdmissionWaiters;
            _retainedAdmissionWaiters = waiter;
            _retainedAdmissionWaiterCount++;
        }
        finally
        {
            _gate.Exit();
        }
    }

    private interface IReceiptWaiter : IWaiter
    {
        ValueTask<RateLimitLease> Receipt { get; }
    }

    internal interface IWaiter
    {
        ref WaiterState State { get; }
        void Publish(RateLimitLease result, bool mayRetain);
        void PublishCanceled(CancellationToken token);
    }

    internal struct WaiterState(ResizableConcurrencyState owner)
    {
        private const int Pending = 0;
        private const int Installed = 1;
        private const int Retired = 2;
        private CancellationTokenRegistration _registration;
        private int _registrationState;

        internal readonly ResizableConcurrencyState Owner = owner;
        internal CancellationToken CancellationToken;
        internal IWaiter? Previous;
        internal IWaiter? Next;
        internal bool IsQueued;
        internal bool CaptureTargetVersion;
        internal bool UseReservedSentinel;

        internal void Begin(CancellationToken token, bool captureTargetVersion, bool useReservedSentinel)
        {
            CancellationToken = token;
            CaptureTargetVersion = captureTargetVersion;
            UseReservedSentinel = useReservedSentinel;
            _registrationState = token.CanBeCanceled ? Pending : Installed;
        }

        internal void InstallRegistration(CancellationTokenRegistration registration)
        {
            _registration = registration;
            if (Interlocked.CompareExchange(ref _registrationState, Installed, Pending) == Pending)
                return;

            // The old producer already detached. This installer alone owns
            // teardown. Only a publisher that joins the installer may recycle.
            _registration = default;
            registration.Dispose();
        }

        internal bool TryRetireRegistration(out bool ready)
        {
            // Only the thread that removed the waiter under _gate may publish
            // it. Without a token there is no concurrent registration installer
            // to fence. Deferred caller notifications have their own handshake.
            if (!CancellationToken.CanBeCanceled)
            {
                ready = _registrationState == Installed;
                _registrationState = Retired;
                return ready;
            }

            int previous = Interlocked.Exchange(ref _registrationState, Retired);
            ready = previous == Installed;
            if (ready)
            {
                var registration = _registration;
                _registration = default;
                registration.Dispose();
            }
            return previous != Retired;
        }
    }

    private sealed class TaskWaiter(ResizableConcurrencyState owner)
        : TaskCompletionSource<RateLimitLease>(TaskCreationOptions.RunContinuationsAsynchronously), IReceiptWaiter
    {
        private WaiterState _state = new(owner);
        public ref WaiterState State => ref _state;
        public ValueTask<RateLimitLease> Receipt => new(Task);
        public void Publish(RateLimitLease result, bool mayRetain) => TrySetResult(result);
        public void PublishCanceled(CancellationToken token) => TrySetCanceled(token);
    }

    private sealed class AdmissionWaiter(ResizableConcurrencyState owner)
        : IReceiptWaiter, IValueTaskSource<RateLimitLease>, IThreadPoolWorkItem
    {
        private const int PublisherRetired = 1;
        private const int Consumed = 2;
        private const int ContinuationClaimed = 1;
        private const int WorkReady = 2;
        private const int ResultPublished = 4;
        private const int OrdinaryContinuation = 8;
        private static readonly ContextCallback InvokeContinuationContext = static state =>
            ((AdmissionWaiter)state!).InvokeContinuation();

        private WaiterState _state = new(owner);
        private ManualResetValueTaskSourceCore<RateLimitLease> _source = new() { RunContinuationsAsynchronously = true };
        private int _reuseState;
        private int _handoff;
        private Action<object?>? _continuation;
        private object? _continuationState;
        private ExecutionContext? _continuationContext;

        public ref WaiterState State => ref _state;
        public ValueTask<RateLimitLease> Receipt => new(this, _source.Version);

        public void Publish(RateLimitLease result, bool mayRetain)
        {
            _source.SetResult(result);
            PublishContinuation();
            // Only a real grant with a fenced old registration is reusable.
            // The consumer may run as soon as PublishContinuation schedules it.
            if (mayRetain)
                Acknowledge(PublisherRetired, Consumed);
        }

        public void PublishCanceled(CancellationToken token)
        {
            _source.SetException(new TaskCanceledException(null, null, token));
            PublishContinuation();
        }

        RateLimitLease IValueTaskSource<RateLimitLease>.GetResult(short token)
        {
            var result = _source.GetResult(token);
            if (result.IsAcquired)
                Acknowledge(Consumed, PublisherRetired);
            return result;
        }

        ValueTaskSourceStatus IValueTaskSource<RateLimitLease>.GetStatus(short token) => _source.GetStatus(token);

        void IValueTaskSource<RateLimitLease>.OnCompleted(
            Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        {
            ArgumentNullException.ThrowIfNull(continuation);
            bool retainedWork = flags is ValueTaskSourceOnCompletedFlags.None
                or ValueTaskSourceOnCompletedFlags.FlowExecutionContext;
            int claimed = ContinuationClaimed | (retainedWork ? 0 : OrdinaryContinuation);
            int observed;
            do
            {
                observed = Volatile.Read(ref _handoff);
                if (token != _source.Version || (observed & ContinuationClaimed) != 0)
                    throw new InvalidOperationException("The concurrency waiter cannot register another continuation.");
            }
            while (Interlocked.CompareExchange(ref _handoff, observed | claimed, observed) != observed);

            if (!retainedWork)
            {
                _source.OnCompleted(continuation, state, token, flags);
                return;
            }

            _continuation = continuation;
            _continuationState = state;
            _continuationContext = flags == ValueTaskSourceOnCompletedFlags.FlowExecutionContext
                ? ExecutionContext.Capture()
                : null;

            // Whichever side finishes second queues this work item strictly once.
            // Do not access fields after publishing WorkReady.
            if ((Interlocked.Or(ref _handoff, WorkReady) & ResultPublished) != 0)
                ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: true);
        }

        private void PublishContinuation()
        {
            if ((Volatile.Read(ref _handoff) & OrdinaryContinuation) == 0 &&
                (Interlocked.Or(ref _handoff, ResultPublished) & WorkReady) != 0)
            {
                ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: true);
            }
        }

        void IThreadPoolWorkItem.Execute()
        {
            var context = _continuationContext;
            _continuationContext = null;
            if (context is null)
                InvokeContinuation();
            else
                ExecutionContext.Run(context, InvokeContinuationContext, this);
        }

        private void InvokeContinuation()
        {
            // Clear fields before invoking: the consumer may consume and return
            // this waiter synchronously.
            var continuation = _continuation!;
            var state = _continuationState;
            _continuation = null;
            _continuationState = null;
            continuation(state);
        }

        private void Acknowledge(int role, int other)
        {
            if (Interlocked.Or(ref _reuseState, role) == other && _source.Version != short.MaxValue)
                _state.Owner.TryRetain(this);
        }

        internal void ResetForRetention()
        {
            _state.CancellationToken = default;
            _continuation = null;
            _continuationState = null;
            _continuationContext = null;
            _source.Reset();
            _reuseState = 0;
            _handoff = 0;
        }
    }
}
