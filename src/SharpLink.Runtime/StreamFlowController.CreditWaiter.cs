namespace SharpLink.Runtime;

internal sealed partial class StreamFlowController
{
    private sealed class CreditWaiter(
        StreamFlowController owner,
        StreamKey key,
        int encodedBytes,
        bool canCreateState = false)
    {
        private const int RegistrationInstalled = 1;
        private const int Retired = 2;
        private readonly TaskCompletionSource<bool> _completion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private CancellationTokenRegistration _registration;
        private int _registrationState;
        public readonly StreamFlowController Owner = owner;
        public readonly StreamKey Key = key;
        public readonly int EncodedBytes = encodedBytes;
        public bool CanCreateState = canCreateState;
        public CreditWaiter? Previous;
        public CreditWaiter? Next;
        public Exception? Rejection;

        public Task WaitAsync(CancellationToken cancellationToken)
        {
            if (cancellationToken.CanBeCanceled && Volatile.Read(ref _registrationState) == 0)
            {
                var registration = cancellationToken.UnsafeRegister(
                    static (state, token) =>
                    {
                        var waiter = (CreditWaiter)state!;
                        waiter.Owner.CancelWaiter(waiter, token);
                    },
                    this);

                // Cancellation may have run synchronously inside UnsafeRegister, or
                // admission may have completed before the registration was installed.
                _registration = registration;
                if (Interlocked.CompareExchange(ref _registrationState, RegistrationInstalled, 0) != 0)
                {
                    _registration = default;
                    registration.Unregister();
                }
            }
            return _completion.Task;
        }

        public void Complete(Exception? rejection)
        {
            RetireRegistration();
            if (rejection is not null)
                _completion.TrySetException(rejection);
            else
                _completion.TrySetResult(true);
        }

        public void CompleteCanceled(CancellationToken cancellationToken)
        {
            RetireRegistration();
            _completion.TrySetCanceled(cancellationToken);
        }

        private void RetireRegistration()
        {
            if (Interlocked.Exchange(ref _registrationState, Retired) == RegistrationInstalled)
            {
                var registration = _registration;
                _registration = default;
                // An in-flight callback has already lost queue membership. Do not
                // wait for it on the publisher that is returning credit.
                registration.Unregister();
            }
        }
    }
}
