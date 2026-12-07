namespace SharpLink.Client;

internal sealed partial class SharpLinkClient
{
    /// <summary>
    /// Owns the retry metadata and optional endpoint-admission lease for one endpoint-bound attempt.
    /// PendingCall remains the exactly-once terminal owner; this observer only projects that terminal
    /// result into retry/admission reporting without maintaining a second completion state machine.
    /// </summary>
    private sealed class AttemptOutcomeState : IPendingCallCompletionObserver
    {
        // Validated RetryAfter values are nonnegative, including zero.
        private const long NoRetryAfterTicks = -1;

        private readonly SharpLinkClient _client;
        private readonly RpcMethodDescriptor _method;
        private long _attemptStarted;
        private long _endpointStarted;
        private int _responseObserved;
        private SharpLinkEndpointCandidate _admissionEndpoint;
        private ISharpLinkEndpointAdmissionPolicy? _admissionPolicy;
        private long _admissionToken;
        private int _hasAdmissionLease;
        private long _retryAfterTicks = NoRetryAfterTicks;

        public AttemptOutcomeState(SharpLinkClient client, RpcMethodDescriptor method)
        {
            _client = client;
            _method = method;
            _attemptStarted = _client._runtimeContext.TimeProvider.GetTimestamp();
            SharpLinkTelemetry.RecordClientAttempt();
        }

        public TimeSpan? RetryAfter
        {
            get
            {
                var ticks = _retryAfterTicks;
                return ticks == NoRetryAfterTicks ? null : TimeSpan.FromTicks(ticks);
            }
        }

        public bool ShouldHonorAdmissionRetryAfter => _retryAfterTicks != NoRetryAfterTicks;

        public void ResetForRetryAttempt()
        {
            if (Volatile.Read(ref _hasAdmissionLease) != 0)
                throw new InvalidOperationException("Cannot reset an attempt outcome while its admission lease is still active.");

            _attemptStarted = _client._runtimeContext.TimeProvider.GetTimestamp();
            Volatile.Write(ref _endpointStarted, 0);
            Volatile.Write(ref _responseObserved, 0);
            _admissionEndpoint = default;
            _admissionPolicy = null;
            _admissionToken = 0;
            _retryAfterTicks = NoRetryAfterTicks;
            SharpLinkTelemetry.RecordClientAttempt();
        }

        public bool TryAcquire(in SharpLinkEndpointCandidate endpoint)
        {
            var policy = _client._endpointAdmissionPolicy;
            if (policy is null)
                return true;

            SharpLinkEndpointAdmissionDecision decision;
            try
            {
                decision = policy.TryAcquire(endpoint, _method);
            }
            catch (Exception exception)
            {
                throw new SharpLinkException(
                    SharpLinkErrorCode.FailedPrecondition,
                    "The endpoint admission policy failed while acquiring an attempt.",
                    exception);
            }

            if (decision.RetryAfter is { } retryAfter && retryAfter < TimeSpan.Zero)
            {
                throw new SharpLinkException(
                    SharpLinkErrorCode.FailedPrecondition,
                    "The endpoint admission policy returned a negative retry delay.");
            }
            if (!decision.IsAllowed)
            {
                if (decision.RetryAfter is { Ticks: var ticks } &&
                    (_retryAfterTicks == NoRetryAfterTicks || ticks < _retryAfterTicks))
                {
                    _retryAfterTicks = ticks;
                }
                if (policy is not SharpLinkCircuitBreaker)
                    SharpLinkTelemetry.RecordEndpointAdmissionRejected("policy");
                return false;
            }

            _admissionEndpoint = endpoint;
            _admissionPolicy = policy;
            _admissionToken = decision.Token;
            _retryAfterTicks = NoRetryAfterTicks;
            Volatile.Write(ref _responseObserved, 0);
            Volatile.Write(
                ref _endpointStarted,
                _client._runtimeContext.TimeProvider.GetTimestamp());
            Volatile.Write(ref _hasAdmissionLease, 1);
            return true;
        }

        public void CompleteWithoutPending(PendingCallCompletionReason reason, Exception? exception = null)
        {
            if (reason is PendingCallCompletionReason.Response or PendingCallCompletionReason.RemoteError)
                Volatile.Write(ref _responseObserved, 1);
            Report(reason, exception);
        }

        public void CompleteLocalFailure(Exception exception)
        {
            var reason = exception switch
            {
                OperationCanceledException => PendingCallCompletionReason.UserCancellation,
                SharpLinkException { Code: SharpLinkErrorCode.DeadlineExceeded } => PendingCallCompletionReason.DeadlineExceeded,
                SharpLinkException { Code: SharpLinkErrorCode.ConnectionClosed } => PendingCallCompletionReason.ConnectionClosed,
                _ => PendingCallCompletionReason.SendFailure
            };
            CompleteWithoutPending(reason, exception);
        }

        public void OnResponseObserved() => Volatile.Write(ref _responseObserved, 1);

        public void OnPendingCallCompleted(in PendingCallCompletion completion)
        {
            if (completion.Reason is PendingCallCompletionReason.Response or PendingCallCompletionReason.RemoteError)
                Volatile.Write(ref _responseObserved, 1);
            Report(completion.Reason, completion.Exception);
        }

        public SharpLinkRetryContext CreateRetryContext(int attempt, Exception exception)
            => new(
                _method,
                attempt,
                GetErrorCode(exception),
                Volatile.Read(ref _responseObserved) != 0,
                _client._runtimeContext.TimeProvider.GetElapsedTime(_attemptStarted));

        private void Report(PendingCallCompletionReason reason, Exception? exception)
        {
            if (Interlocked.Exchange(ref _hasAdmissionLease, 0) == 0)
                return;

            var policy = _admissionPolicy;
            _admissionPolicy = null;
            if (policy is null)
                return;
            var outcome = new SharpLinkEndpointOutcome(
                _admissionEndpoint,
                _method,
                ToOutcomeKind(reason, exception),
                exception is null ? null : GetErrorCode(exception),
                Volatile.Read(ref _responseObserved) != 0,
                _client._runtimeContext.TimeProvider.GetElapsedTime(
                    Volatile.Read(ref _endpointStarted)));
            try
            {
                policy.Report(outcome, _admissionToken);
            }
            catch (Exception reportException)
            {
                try
                {
                    _client._logger.LogError(reportException, "SharpLink endpoint admission policy report failed.");
                }
                catch (Exception)
                {
                    // Reporting the admission diagnostic already failed. A secondary logger
                    // failure must not escape into the authoritative pending-call completion.
                }
            }
        }
    }

    private static SharpLinkEndpointOutcomeKind ToOutcomeKind(
        PendingCallCompletionReason reason,
        Exception? exception)
        => reason switch
        {
            PendingCallCompletionReason.Response or PendingCallCompletionReason.LocalStreamComplete => SharpLinkEndpointOutcomeKind.Success,
            PendingCallCompletionReason.RemoteError => SharpLinkEndpointOutcomeKind.RemoteError,
            PendingCallCompletionReason.RemoteStreamComplete when exception is null => SharpLinkEndpointOutcomeKind.Success,
            PendingCallCompletionReason.RemoteStreamComplete => SharpLinkEndpointOutcomeKind.RemoteError,
            PendingCallCompletionReason.SendFailure => SharpLinkEndpointOutcomeKind.SendFailure,
            PendingCallCompletionReason.ConnectionClosed => SharpLinkEndpointOutcomeKind.ConnectionClosed,
            PendingCallCompletionReason.GoAway => SharpLinkEndpointOutcomeKind.GoAway,
            PendingCallCompletionReason.DeadlineExceeded => SharpLinkEndpointOutcomeKind.DeadlineExceeded,
            _ => SharpLinkEndpointOutcomeKind.Cancelled
        };

    private static SharpLinkErrorCode? GetErrorCode(Exception exception)
        => exception switch
        {
            SharpLinkException sharpLinkException => sharpLinkException.Code,
            IOException or ObjectDisposedException => SharpLinkErrorCode.ConnectionClosed,
            _ => null
        };
}
