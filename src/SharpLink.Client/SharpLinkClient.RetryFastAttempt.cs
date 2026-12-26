using System.Threading.Tasks.Sources;

namespace SharpLink.Client;

internal sealed partial class SharpLinkClient
{
    private AttemptOutcomeState? CreateAttempt1Outcome(
        in RpcMethodDescriptor method,
        ClientRetryGeneration generation)
    {
        if (generation.Policy is not null)
        {
            return _endpointAdmissionPolicy is null
                ? RentRetryAttemptOutcome(method)
                : new AttemptOutcomeState(this, method);
        }

        if (_endpointAdmissionPolicy is not null)
            return new AttemptOutcomeState(this, method);

        if (generation.Settings.MaxAttempts > 1 && CanRetryByDefault(SharpLinkErrorCode.Unavailable))
            return RentRetryAttemptOutcome(method);

        SharpLinkTelemetry.RecordClientAttempt();
        return null;
    }

    private ValueTask<TResponse> CompleteFailedFastAttempt1<TResponse>(
        AttemptOutcomeState? outcome,
        bool releaseLogicalInvocation,
        Exception exception)
    {
        try { (outcome as RetryAttemptOutcomeState)?.Release(); }
        finally
        {
            if (releaseLogicalInvocation)
                ReleaseDirectLogicalInvocation();
        }
        return exception is OperationCanceledException canceled && canceled.CancellationToken.IsCancellationRequested
            ? ValueTask.FromCanceled<TResponse>(canceled.CancellationToken)
            : ValueTask.FromException<TResponse>(exception);
    }

    private ValueTask<TResponse> InvokeUnaryRetryFastAttempt1Async<TRequest, TResponse>(
        RpcMethodDescriptor method,
        TRequest request,
        IRpcCodec<TRequest> requestCodec,
        IRpcCodec<TResponse> responseCodec,
        ResolvedCallControl control,
        RpcMetricIdentity? metricIdentity,
        CancellationToken cancellationToken,
        bool releaseLogicalInvocation)
    {
        EndpointRetrySelectionState selection = default;
        AttemptOutcomeState? outcome = null;
        var generation = control.RetryGeneration!;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureLogicalCallProgress(control);
            outcome = CreateAttempt1Outcome(in method, generation);
            var eligibleBuiltinDeferral = outcome is not null &&
                1 < generation.Settings.MaxAttempts &&
                generation.Policy is null &&
                ReferenceEquals(_runtimeContext.TimeProvider, TimeProvider.System);
            var deferAdmissionDenial = _endpointAdmissionPolicy is not null && eligibleBuiltinDeferral &&
                (_cluster is null || control.SiteForDispatch.IsBalanced);

            ValueTask<TResponse>? invocation;
            try
            {
                invocation = InvokeUnaryRetryAttemptAsync(
                    method,
                    method.MethodId,
                    method.HasResponsePayload,
                    request,
                    requestCodec,
                    responseCodec,
                    control,
                    ref selection,
                    outcome,
                    cancellationToken,
                    deferAdmissionDenial,
                    eligibleBuiltinDeferral && CanRetryByDefault(SharpLinkErrorCode.Unavailable));
            }
            catch (OperationCanceledException exception)
            {
                return CompleteFailedFastAttempt1<TResponse>(outcome, releaseLogicalInvocation, exception);
            }
            catch (Exception exception)
            {
                return HandleAttempt1Failure(
                    method, request, requestCodec, responseCodec, control, metricIdentity,
                    cancellationToken, selection, outcome, releaseLogicalInvocation, exception);
            }

            if (invocation is not { } pending)
            {
                return HandleAttempt1DeferredDenial(
                    method, request, requestCodec, responseCodec, control, metricIdentity,
                    cancellationToken, selection, outcome, releaseLogicalInvocation);
            }

            if (pending.IsCompletedSuccessfully)
            {
                var response = pending.Result;
                try
                {
                    EnsureLogicalCallProgress(control);
                }
                catch (Exception exception)
                {
                    return HandleAttempt1Failure(
                        method, request, requestCodec, responseCodec, control, metricIdentity,
                        cancellationToken, selection, outcome, releaseLogicalInvocation, exception);
                }

                if (outcome?.TryConsumeBuiltinWireRetry() == true)
                {
                    return HandleAttempt1WireUnavailable(
                        method, request, requestCodec, responseCodec, control, metricIdentity,
                        cancellationToken, selection, outcome, releaseLogicalInvocation);
                }

                (outcome as RetryAttemptOutcomeState)?.Release();
                if (releaseLogicalInvocation)
                    ReleaseDirectLogicalInvocation();
                return ValueTask.FromResult(response);
            }

            return UnaryRetryFastAttempt<TRequest, TResponse>.AttachPending(
                this, method, request, requestCodec, responseCodec, control, metricIdentity,
                cancellationToken, selection, outcome, releaseLogicalInvocation, pending);
        }
        catch (Exception exception)
        {
            return CompleteFailedFastAttempt1<TResponse>(outcome, releaseLogicalInvocation, exception);
        }
    }

    private ValueTask<TResponse> HandleAttempt1Failure<TRequest, TResponse>(
        RpcMethodDescriptor method,
        TRequest request,
        IRpcCodec<TRequest> requestCodec,
        IRpcCodec<TResponse> responseCodec,
        ResolvedCallControl control,
        RpcMetricIdentity? metricIdentity,
        CancellationToken cancellationToken,
        EndpointRetrySelectionState selection,
        AttemptOutcomeState? outcome,
        bool releaseLogicalInvocation,
        Exception exception)
    {
        if (exception is SharpLinkException { Code: SharpLinkErrorCode.DeadlineExceeded })
            _ = control.LogicalCall?.TryClaimDeadline();

        SharpLinkRetryDecision decision;
        try
        {
            EnsureLogicalCallProgress(control);
            if (control.RetryGeneration!.Settings.MaxAttempts == 1)
                return CompleteFailedFastAttempt1<TResponse>(outcome, releaseLogicalInvocation, exception);

            decision = DecideRetryAfterAttemptFailure(
                attempt: 1, GetErrorCode(exception), outcome, control.RetryGeneration!, control);
            if (!decision.ShouldRetry)
                return CompleteFailedFastAttempt1<TResponse>(outcome, releaseLogicalInvocation, exception);
        }
        catch (Exception decisionFailure)
        {
            return CompleteFailedFastAttempt1<TResponse>(outcome, releaseLogicalInvocation, decisionFailure);
        }

        return ContinueSelectedUnaryRetryAsync(
            method, request, requestCodec, responseCodec, control, metricIdentity,
            cancellationToken, selection, outcome, decision, releaseLogicalInvocation);
    }

    private ValueTask<TResponse> HandleAttempt1DeferredDenial<TRequest, TResponse>(
        RpcMethodDescriptor method,
        TRequest request,
        IRpcCodec<TRequest> requestCodec,
        IRpcCodec<TResponse> responseCodec,
        ResolvedCallControl control,
        RpcMetricIdentity? metricIdentity,
        CancellationToken cancellationToken,
        EndpointRetrySelectionState selection,
        AttemptOutcomeState? outcome,
        bool releaseLogicalInvocation)
    {
        SharpLinkRetryDecision decision;
        try
        {
            EnsureLogicalCallProgress(control);
            decision = DecideRetryAfterAttemptFailure(
                attempt: 1, SharpLinkErrorCode.Unavailable, outcome, control.RetryGeneration!, control);
            if (!decision.ShouldRetry)
            {
                var rejection = _cluster is null
                    ? CreateFixedAdmissionRejection()
                    : CreateUnadmittedClusterException();
                return CompleteFailedFastAttempt1<TResponse>(outcome, releaseLogicalInvocation, rejection);
            }
        }
        catch (Exception failure)
        {
            return CompleteFailedFastAttempt1<TResponse>(outcome, releaseLogicalInvocation, failure);
        }

        return ContinueSelectedUnaryRetryAsync(
            method, request, requestCodec, responseCodec, control, metricIdentity,
            cancellationToken, selection, outcome, decision, releaseLogicalInvocation);
    }

    private ValueTask<TResponse> HandleAttempt1WireUnavailable<TRequest, TResponse>(
        RpcMethodDescriptor method,
        TRequest request,
        IRpcCodec<TRequest> requestCodec,
        IRpcCodec<TResponse> responseCodec,
        ResolvedCallControl control,
        RpcMetricIdentity? metricIdentity,
        CancellationToken cancellationToken,
        EndpointRetrySelectionState selection,
        AttemptOutcomeState? outcome,
        bool releaseLogicalInvocation)
    {
        SharpLinkRetryDecision decision;
        try
        {
            decision = DecideRetryAfterAttemptFailure(
                attempt: 1, SharpLinkErrorCode.Unavailable, outcome, control.RetryGeneration!, control);
        }
        catch (Exception failure)
        {
            return CompleteFailedFastAttempt1<TResponse>(outcome, releaseLogicalInvocation, failure);
        }

        return ContinueSelectedUnaryRetryAsync(
            method, request, requestCodec, responseCodec, control, metricIdentity,
            cancellationToken, selection, outcome, decision, releaseLogicalInvocation);
    }

    // Cross-thread bounded pooled IValueTaskSource<TResponse> for retry Attempt #1.
    // Eliminates single-slot [ThreadStatic] PoolingAsyncValueTaskMethodBuilder misses
    // across 32-core caller/IO threads and concurrent waves on the happy path, and hands
    // off to the async retry loop only when Attempt #1 actually needs a retry.
    private sealed class UnaryRetryFastAttempt<TRequest, TResponse> : IValueTaskSource<TResponse>
    {
        private const int PoolCapacity = 32;
        private static readonly UnaryRetryFastAttempt<TRequest, TResponse>?[] Pool =
            new UnaryRetryFastAttempt<TRequest, TResponse>?[PoolCapacity];

        private readonly Action _onAttempt1Completed;
        private readonly Action _onFallbackCompleted;
        private ManualResetValueTaskSourceCore<TResponse> _core;
        private ConfiguredValueTaskAwaitable<TResponse>.ConfiguredValueTaskAwaiter _awaiter;
        private ConfiguredValueTaskAwaitable<TResponse>.ConfiguredValueTaskAwaiter _fallbackAwaiter;

        private SharpLinkClient? _client;
        private RpcMethodDescriptor _method;
        private TRequest _request = default!;
        private IRpcCodec<TRequest>? _requestCodec;
        private IRpcCodec<TResponse>? _responseCodec;
        private ResolvedCallControl _control;
        private RpcMetricIdentity? _metricIdentity;
        private CancellationToken _cancellationToken;
        private EndpointRetrySelectionState _selection;
        private AttemptOutcomeState? _outcome;
        private bool _releaseLogicalInvocation;

        private UnaryRetryFastAttempt()
        {
            _onAttempt1Completed = OnAttempt1Completed;
            _onFallbackCompleted = OnFallbackCompleted;
        }

        internal static ValueTask<TResponse> AttachPending(
            SharpLinkClient client,
            RpcMethodDescriptor method,
            TRequest request,
            IRpcCodec<TRequest> requestCodec,
            IRpcCodec<TResponse> responseCodec,
            ResolvedCallControl control,
            RpcMetricIdentity? metricIdentity,
            CancellationToken cancellationToken,
            EndpointRetrySelectionState selection,
            AttemptOutcomeState? outcome,
            bool releaseLogicalInvocation,
            ValueTask<TResponse> pending)
        {
            var runner = Rent();
            var version = runner._core.Version;
            var awaiter = pending.ConfigureAwait(false).GetAwaiter();
            runner._awaiter = awaiter;
            runner._client = client;
            runner._method = method;
            runner._request = request;
            runner._requestCodec = requestCodec;
            runner._responseCodec = responseCodec;
            runner._control = control;
            runner._metricIdentity = metricIdentity;
            runner._cancellationToken = cancellationToken;
            runner._selection = selection;
            runner._outcome = outcome;
            runner._releaseLogicalInvocation = releaseLogicalInvocation;
            try
            {
                awaiter.UnsafeOnCompleted(runner._onAttempt1Completed);
            }
            catch (Exception exception)
            {
                if (runner._client is not null)
                {
                    runner.ClearAttempt1State();
                    return client.CompleteFailedFastAttempt1<TResponse>(outcome, releaseLogicalInvocation, exception);
                }
            }
            return new ValueTask<TResponse>(runner, version);
        }

        private void ClearAttempt1State()
        {
            _awaiter = default;
            _client = null;
            _method = default;
            _request = default!;
            _requestCodec = null;
            _responseCodec = null;
            _control = default;
            _metricIdentity = null;
            _cancellationToken = default;
            _selection = default;
            _outcome = null;
            _releaseLogicalInvocation = false;
        }

        private void OnAttempt1Completed()
        {
            var awaiter = _awaiter;
            var client = _client!;
            var method = _method;
            var request = _request;
            var requestCodec = _requestCodec!;
            var responseCodec = _responseCodec!;
            var control = _control;
            var metricIdentity = _metricIdentity;
            var cancellationToken = _cancellationToken;
            var selection = _selection;
            var outcome = _outcome;
            var releaseLogicalInvocation = _releaseLogicalInvocation;
            ClearAttempt1State();

            TResponse response;
            try
            {
                response = awaiter.GetResult();
                EnsureLogicalCallProgress(control);
            }
            catch (OperationCanceledException exception)
            {
                FinishTerminalException(client, outcome, releaseLogicalInvocation, exception);
                return;
            }
            catch (Exception exception)
            {
                if (exception is SharpLinkException { Code: SharpLinkErrorCode.DeadlineExceeded })
                    _ = control.LogicalCall?.TryClaimDeadline();

                SharpLinkRetryDecision decision;
                try
                {
                    EnsureLogicalCallProgress(control);
                    if (control.RetryGeneration!.Settings.MaxAttempts == 1)
                    {
                        FinishTerminalException(client, outcome, releaseLogicalInvocation, exception);
                        return;
                    }

                    decision = DecideRetryAfterAttemptFailure(
                        attempt: 1, GetErrorCode(exception), outcome, control.RetryGeneration!, control);
                    if (!decision.ShouldRetry)
                    {
                        FinishTerminalException(client, outcome, releaseLogicalInvocation, exception);
                        return;
                    }
                }
                catch (Exception decisionFailure)
                {
                    FinishTerminalException(client, outcome, releaseLogicalInvocation, decisionFailure);
                    return;
                }

                StartFallback(client.ContinueSelectedUnaryRetryAsync(
                    method, request, requestCodec, responseCodec, control, metricIdentity,
                    cancellationToken, selection, outcome, decision, releaseLogicalInvocation));
                return;
            }

            if (outcome?.TryConsumeBuiltinWireRetry() == true)
            {
                SharpLinkRetryDecision decision;
                try
                {
                    decision = DecideRetryAfterAttemptFailure(
                        attempt: 1, SharpLinkErrorCode.Unavailable, outcome, control.RetryGeneration!, control);
                }
                catch (Exception decisionFailure)
                {
                    FinishTerminalException(client, outcome, releaseLogicalInvocation, decisionFailure);
                    return;
                }

                StartFallback(client.ContinueSelectedUnaryRetryAsync(
                    method, request, requestCodec, responseCodec, control, metricIdentity,
                    cancellationToken, selection, outcome, decision, releaseLogicalInvocation));
                return;
            }

            try { (outcome as RetryAttemptOutcomeState)?.Release(); }
            finally
            {
                if (releaseLogicalInvocation)
                    client.ReleaseDirectLogicalInvocation();
            }
            _core.SetResult(response);
        }

        private void FinishTerminalException(
            SharpLinkClient client,
            AttemptOutcomeState? outcome,
            bool releaseLogicalInvocation,
            Exception exception)
        {
            try { (outcome as RetryAttemptOutcomeState)?.Release(); }
            finally
            {
                if (releaseLogicalInvocation)
                    client.ReleaseDirectLogicalInvocation();
            }
            _core.SetException(exception);
        }

        private void StartFallback(ValueTask<TResponse> fallback)
        {
            var awaiter = fallback.ConfigureAwait(false).GetAwaiter();
            if (awaiter.IsCompleted)
            {
                CompleteFromFallbackAwaiter(awaiter);
                return;
            }

            _fallbackAwaiter = awaiter;
            awaiter.UnsafeOnCompleted(_onFallbackCompleted);
        }

        private void OnFallbackCompleted()
        {
            var awaiter = _fallbackAwaiter;
            _fallbackAwaiter = default;
            CompleteFromFallbackAwaiter(awaiter);
        }

        private void CompleteFromFallbackAwaiter(
            ConfiguredValueTaskAwaitable<TResponse>.ConfiguredValueTaskAwaiter awaiter)
        {
            try
            {
                _core.SetResult(awaiter.GetResult());
            }
            catch (Exception exception)
            {
                _core.SetException(exception);
            }
        }

        public TResponse GetResult(short token)
        {
            try
            {
                return _core.GetResult(token);
            }
            finally
            {
                _core.Reset();
                Return(this);
            }
        }

        public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
            => _core.OnCompleted(continuation, state, token, flags);

        private static UnaryRetryFastAttempt<TRequest, TResponse> Rent()
        {
            var home = Environment.CurrentManagedThreadId & (PoolCapacity - 1);
            for (var offset = 0; offset < PoolCapacity; offset++)
            {
                ref var slot = ref Pool[(home + offset) & (PoolCapacity - 1)];
                var candidate = Volatile.Read(ref slot);
                if (candidate is not null &&
                    ReferenceEquals(Interlocked.CompareExchange(ref slot, null, candidate), candidate))
                    return candidate;
            }
            return new UnaryRetryFastAttempt<TRequest, TResponse>();
        }

        private static void Return(UnaryRetryFastAttempt<TRequest, TResponse> runner)
        {
            var home = Environment.CurrentManagedThreadId & (PoolCapacity - 1);
            for (var offset = 0; offset < PoolCapacity; offset++)
            {
                ref var slot = ref Pool[(home + offset) & (PoolCapacity - 1)];
                if (Volatile.Read(ref slot) is null &&
                    Interlocked.CompareExchange(ref slot, runner, null) is null)
                    return;
            }
        }
    }
}
