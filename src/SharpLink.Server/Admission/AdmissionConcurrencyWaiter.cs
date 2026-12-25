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

    private IWaiter RentWaiterLocked(
        CancellationToken token,
        bool captureTargetVersion,
        bool forAdmission,
        bool useReservedSentinel = false)
    {
        IWaiter waiter;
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

    private ValueTask<RateLimitLease> RegisterWaiter(IWaiter waiter)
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
        return waiter.Receipt;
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

    private interface IWaiter
    {
        ref WaiterState State { get; }
        ValueTask<RateLimitLease> Receipt { get; }
        void Publish(RateLimitLease result, bool mayRetain);
        void PublishCanceled(CancellationToken token);
    }

    private struct WaiterState(ResizableConcurrencyState owner)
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
            // teardown, and that receipt cannot enter the cache.
            _registration = default;
            registration.Dispose();
        }

        internal bool TryRetireRegistration(out bool ready)
        {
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
        : TaskCompletionSource<RateLimitLease>(TaskCreationOptions.RunContinuationsAsynchronously), IWaiter
    {
        private WaiterState _state = new(owner);
        public ref WaiterState State => ref _state;
        public ValueTask<RateLimitLease> Receipt => new(Task);
        public void Publish(RateLimitLease result, bool mayRetain) => TrySetResult(result);
        public void PublishCanceled(CancellationToken token) => TrySetCanceled(token);
    }

    private sealed class AdmissionWaiter(ResizableConcurrencyState owner) : IWaiter, IValueTaskSource<RateLimitLease>
    {
        private const int PublisherRetired = 1;
        private const int Consumed = 2;
        private WaiterState _state = new(owner);
        private ManualResetValueTaskSourceCore<RateLimitLease> _source = new() { RunContinuationsAsynchronously = true };
        private int _reuseState;

        public ref WaiterState State => ref _state;
        public ValueTask<RateLimitLease> Receipt => new(this, _source.Version);

        public void Publish(RateLimitLease result, bool mayRetain)
        {
            _source.SetResult(result);
            // Only a real grant with a fenced old registration is reusable.
            // The consumer may run as soon as SetResult schedules it.
            if (mayRetain)
                Acknowledge(PublisherRetired, Consumed);
        }

        public void PublishCanceled(CancellationToken token)
            => _source.SetException(new TaskCanceledException(null, null, token));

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
            => _source.OnCompleted(continuation, state, token, flags);

        private void Acknowledge(int role, int other)
        {
            if (Interlocked.Or(ref _reuseState, role) == other)
                _state.Owner.TryRetain(this);
        }

        internal void ResetForRetention()
        {
            _state.CancellationToken = default;
            _source.Reset();
            _reuseState = 0;
        }
    }
}
