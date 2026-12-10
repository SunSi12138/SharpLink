using System.Threading.RateLimiting;
using System.Threading.Tasks.Sources;

namespace SharpLink.Server;

internal sealed partial class AdmissionRateState
{
    internal static Action<object>? BeforeOldCallbackProbe;
    internal static Action<object>? BeforeJoiningOldCallbackProbe;

    internal int RetainedFixedWaitersForTests => _fixedCounter!.RetainedWaitersForTests;

    internal Action? BeforeFixedWaiterRegistrationForTests
    {
        set => _fixedCounter!.BeforeWaiterRegistrationForTests = value;
    }

    private sealed partial class Counter
    {
        private const int RetainedAdmissionWaiterLimit = 16;
        private FixedAdmissionWaiter? _idleAdmissionWaiters;
        private int _idleAdmissionWaiterCount;

        internal Action? BeforeWaiterRegistrationForTests { get; set; }

        internal int RetainedWaitersForTests
        {
            get
            {
                lock (_gate)
                    return _idleAdmissionWaiterCount;
            }
        }

        private FixedAdmissionWaiter RentAdmissionWaiterLocked(CancellationToken token)
        {
            var waiter = _idleAdmissionWaiters;
            if (waiter is not null)
            {
                _idleAdmissionWaiters = (FixedAdmissionWaiter?)waiter.Next;
                _idleAdmissionWaiterCount--;
                waiter.Next = null;
            }
            else
            {
                waiter = new FixedAdmissionWaiter(this);
            }
            waiter.Begin(token);
            return waiter;
        }

        private void TryRetainAdmissionWaiter(FixedAdmissionWaiter waiter)
        {
            // Sharing the counter gate is optional for return; grants must not wait to cache a node.
            if (!_gate.TryEnter())
                return;
            try
            {
                if (_disposed != 0 || _idleAdmissionWaiterCount == RetainedAdmissionWaiterLimit)
                    return;
                waiter.ResetForRetention();
                waiter.Next = _idleAdmissionWaiters;
                _idleAdmissionWaiters = waiter;
                _idleAdmissionWaiterCount++;
            }
            finally
            {
                _gate.Exit();
            }
        }

        private sealed class FixedAdmissionWaiter(Counter owner) : IAdmissionRateWaiter, IValueTaskSource<RateLimitLease>
        {
            private const int RegistrationPending = 0;
            private const int RegistrationInstalled = 1;
            private const int RegistrationRetired = 2;
            private const int GrantPublished = 1;
            private const int GrantConsumed = 2;

            private CancellationToken _token;
            private CancellationTokenRegistration _registration;
            private ManualResetValueTaskSourceCore<RateLimitLease> _completion = new() { RunContinuationsAsynchronously = true };
            private int _registrationState;
            private int _grantState;

            public IAdmissionRateWaiter? Previous { get; set; }
            public IAdmissionRateWaiter? Next { get; set; }
            public bool IsQueued { get; set; }

            internal void Begin(CancellationToken token)
            {
                _token = token;
                _registrationState = token.CanBeCanceled ? RegistrationPending : RegistrationInstalled;
            }

            public ValueTask<RateLimitLease> RegisterAndGetReceipt()
            {
                var receipt = new ValueTask<RateLimitLease>(this, _completion.Version);
                var token = _token;
                if (token.CanBeCanceled)
                {
                    var registration = token.UnsafeRegister(
                        static state =>
                        {
                            var waiter = (FixedAdmissionWaiter)state!;
                            BeforeOldCallbackProbe?.Invoke(waiter);
                            waiter.Cancel();
                        },
                        this);
                    _registration = registration;
                    if (Interlocked.CompareExchange(ref _registrationState, RegistrationInstalled, RegistrationPending)
                        != RegistrationPending)
                    {
                        // The detached producer cannot cache this node. Only this late installer owns
                        // the registration if the grant won before installation.
                        _registration = default;
                        registration.Dispose();
                    }
                }
                return receipt;
            }

            private void Cancel() => owner.CancelWaiter(this);

            public void CompleteGranted()
            {
                if (!TryRetireRegistration(out var ready))
                    return;
                _completion.SetResult(AdmissionRateLeases.Acquired);
                if (ready)
                    Acknowledge(GrantPublished, GrantConsumed);
            }

            public void CompleteCanceled()
            {
                if (TryRetireRegistration(out _))
                    _completion.SetException(new TaskCanceledException(null, null, _token));
            }

            public void CompleteFailed()
            {
                if (TryRetireRegistration(out _))
                    _completion.SetResult(AdmissionRateLeases.Failed);
            }

            private bool TryRetireRegistration(out bool ready)
            {
                var previous = Interlocked.Exchange(ref _registrationState, RegistrationRetired);
                ready = previous == RegistrationInstalled;
                if (ready)
                {
                    var registration = _registration;
                    _registration = default;
                    BeforeJoiningOldCallbackProbe?.Invoke(this);
                    registration.Dispose();
                }
                return previous != RegistrationRetired;
            }

            RateLimitLease IValueTaskSource<RateLimitLease>.GetResult(short token)
            {
                var result = _completion.GetResult(token);
                if (result.IsAcquired)
                    Acknowledge(GrantConsumed, GrantPublished);
                return result;
            }

            ValueTaskSourceStatus IValueTaskSource<RateLimitLease>.GetStatus(short token) => _completion.GetStatus(token);

            void IValueTaskSource<RateLimitLease>.OnCompleted(
                Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
                => _completion.OnCompleted(continuation, state, token, flags);

            private void Acknowledge(int role, int other)
            {
                if (Interlocked.Or(ref _grantState, role) == other)
                    owner.TryRetainAdmissionWaiter(this);
            }

            internal void ResetForRetention()
            {
                _token = default;
                _completion.Reset();
                _grantState = 0;
            }
        }
    }
}
