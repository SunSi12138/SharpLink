namespace SharpLink.Runtime;

internal sealed partial class StreamFlowController
{
    private class CreditWaiter
    {
        private const int RegistrationInstalled = 1;
        private const int Retired = 2;
        private readonly TaskCompletionSource<bool>? _completion;
        private CancellationTokenRegistration _registration;
        private int _registrationState;
        public readonly StreamFlowController Owner;
        public StreamKey Key { get; private set; }
        public int EncodedBytes { get; private set; }
        public bool CanCreateState;
        public bool ReturnFalseOnCancel;
        public CreditWaiter? Previous;
        public CreditWaiter? Next;
        public Exception? Rejection;

        internal CreditWaiter(StreamFlowController owner, StreamKey key, int encodedBytes, bool canCreateState)
            : this(owner)
        {
            Prepare(key, encodedBytes, canCreateState);
            _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        protected CreditWaiter(StreamFlowController owner) => Owner = owner;

        protected void Prepare(StreamKey key, int encodedBytes, bool canCreateState)
        {
            Key = key;
            EncodedBytes = encodedBytes;
            CanCreateState = canCreateState;
            ReturnFalseOnCancel = false;
            Rejection = null;
            _registrationState = 0;
        }

        public ValueTask WaitAsync(CancellationToken cancellationToken)
        {
            RegisterCancellation(cancellationToken);
            return Completion;
        }

        public ValueTask<bool> WaitResultAsync(CancellationToken cancellationToken)
        {
            RegisterCancellation(cancellationToken);
            return CompletionResult;
        }

        private void RegisterCancellation(CancellationToken cancellationToken)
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
                    if (!registration.Unregister())
                        RejectReuse();
                }
            }
        }

        protected virtual ValueTask Completion => new(_completion!.Task);
        protected virtual ValueTask<bool> CompletionResult => new(_completion!.Task);
        protected virtual void RejectReuse() { }

        public virtual void Complete(Exception? rejection)
        {
            RetireRegistration();
            if (rejection is not null)
                _completion!.TrySetException(rejection);
            else
                _completion!.TrySetResult(true);
        }

        public virtual void CompleteCanceled(CancellationToken cancellationToken)
        {
            RetireRegistration();
            if (ReturnFalseOnCancel)
                _completion!.TrySetResult(false);
            else
                _completion!.TrySetCanceled(cancellationToken);
        }

        protected void RetireRegistration()
        {
            if (Interlocked.Exchange(ref _registrationState, Retired) == RegistrationInstalled)
            {
                var registration = _registration;
                _registration = default;
                // An in-flight callback has already lost queue membership. Do not
                // wait for it on the publisher that is returning credit.
                if (!registration.Unregister())
                    RejectReuse();
            }
        }
    }
}
