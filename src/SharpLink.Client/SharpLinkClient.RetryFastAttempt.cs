namespace SharpLink.Client;

internal sealed partial class SharpLinkClient
{
    private AttemptOutcomeState? CreateAttemptOutcome(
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

    private ValueTask<TResponse> InvokeUnaryRetryFastAttempt1Async<TRequest, TResponse>(
        RpcMethodDescriptor method, TRequest request, IRpcCodec<TRequest> requestCodec,
        IRpcCodec<TResponse> responseCodec, ResolvedCallControl control, RpcMetricIdentity? metricIdentity,
        CancellationToken cancellationToken, bool releaseLogicalInvocation)
    {
        var attempt = new FirstUnaryAttempt<TRequest, TResponse>(
            this, method, request, requestCodec, responseCodec, control, metricIdentity, cancellationToken);
        return attempt.StartAsync(releaseLogicalInvocation).GetAwaiter().GetResult();
    }

    // Copy only a suspended first attempt into a shared observer. All retries, including
    // the first backoff, use the regular loop and its cancellation and outcome ownership.
    private struct FirstUnaryAttempt<TRequest, TResponse>(
        SharpLinkClient client, RpcMethodDescriptor method, TRequest request,
        IRpcCodec<TRequest> requestCodec, IRpcCodec<TResponse> responseCodec,
        ResolvedCallControl control, RpcMetricIdentity? metricIdentity, CancellationToken cancellationToken)
        : IUnaryCompletion<TResponse>
    {
        private EndpointRetrySelectionState _selection;
        private AttemptOutcomeState? _outcome;

        // Keep synchronous policy, codec and listener writes inside the same copy-on-write
        // ExecutionContext boundary as an async retry loop. This launch never suspends.
#pragma warning disable CS1998
        internal async ValueTask<ValueTask<TResponse>> StartAsync(bool releaseLogicalInvocation)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                EnsureLogicalCallProgress(control);
                var generation = control.RetryGeneration!;
                _outcome = client.CreateAttemptOutcome(method, generation);
                // RecordClientAttempt can synchronously attach an Activity listener.
                // Let the normal loop sample it without counting the first attempt twice.
                if (control.TelemetryDetailMode == SharpLinkTelemetryDetailMode.Detailed &&
                    SharpLinkTelemetry.ClientActivitySource.HasListeners())
                    return Handoff(Continue(default), releaseLogicalInvocation);

                var defer = _outcome is not null && generation.Settings.MaxAttempts > 1 &&
                    generation.Policy is null && ReferenceEquals(client._runtimeContext.TimeProvider, TimeProvider.System);
                var deferAdmission = client._endpointAdmissionPolicy is not null && defer &&
                    (client._cluster is null || control.SiteForDispatch.IsBalanced);

                ValueTask<TResponse>? invocation;
                try
                {
                    invocation = client.InvokeUnaryRetryAttemptAsync(
                        method, method.MethodId, method.HasResponsePayload, request, requestCodec, responseCodec,
                        control, ref _selection, _outcome, cancellationToken, deferAdmission,
                        defer && CanRetryByDefault(SharpLinkErrorCode.Unavailable));
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    if (!TryRetry(exception, out var retry))
                        throw;
                    return Handoff(retry, releaseLogicalInvocation);
                }

                if (invocation is not { } pending)
                {
                    EnsureLogicalCallProgress(control);
                    return Handoff(RetryUnavailable(), releaseLogicalInvocation);
                }

                if (pending.IsCompleted)
                    return Handoff(Complete(pending), releaseLogicalInvocation);

                var result = UnaryCompletionSource<TResponse, FirstUnaryAttempt<TRequest, TResponse>>.Attach(
                    pending, this, releaseLogicalInvocation ? client : null);
                _outcome = null; // The suspended copy owns it now.
                return result;
            }
            catch (Exception exception)
            {
                ReleaseOutcome();
                if (releaseLogicalInvocation)
                    client.ReleaseDirectLogicalInvocation();
                var builder = AsyncValueTaskMethodBuilder<TResponse>.Create();
                builder.SetException(exception);
                return builder.Task;
            }
        }
#pragma warning restore CS1998

        private ValueTask<TResponse> Handoff(ValueTask<TResponse> result, bool releaseLogicalInvocation)
            => releaseLogicalInvocation
                ? UnaryCompletionObserver<TResponse>.ObserveLogical(result, client, consumeCompleted: true)
                : result;

        public ValueTask<TResponse> Complete(ValueTask<TResponse> invocation)
        {
            try
            {
                TResponse response;
                try
                {
                    response = invocation.GetAwaiter().GetResult();
                    EnsureLogicalCallProgress(control);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    if (TryRetry(exception, out var retry))
                        return retry;
                    throw;
                }

                return _outcome?.TryConsumeBuiltinWireRetry() == true
                    ? RetryUnavailable()
                    : ValueTask.FromResult(response);
            }
            finally { ReleaseOutcome(); }
        }

        private void ReleaseOutcome()
        {
            var outcome = _outcome;
            _outcome = null;
            (outcome as RetryAttemptOutcomeState)?.Release();
        }

        private bool TryRetry(Exception exception, out ValueTask<TResponse> retry)
        {
            if (exception is SharpLinkException { Code: SharpLinkErrorCode.DeadlineExceeded })
                _ = control.LogicalCall?.TryClaimDeadline();
            EnsureLogicalCallProgress(control);
            var generation = control.RetryGeneration!;
            if (generation.Settings.MaxAttempts > 1)
            {
                var decision = DecideRetryAfterAttemptFailure(1, GetErrorCode(exception), _outcome, generation, control);
                if (decision.ShouldRetry)
                {
                    retry = Continue(decision);
                    return true;
                }
            }
            retry = default;
            return false;
        }

        private ValueTask<TResponse> RetryUnavailable()
        {
            var decision = DecideRetryAfterAttemptFailure(
                1, SharpLinkErrorCode.Unavailable, _outcome, control.RetryGeneration!, control);
            if (!decision.ShouldRetry)
                throw client._cluster is null ? CreateFixedAdmissionRejection() : CreateUnadmittedClusterException();
            return Continue(decision);
        }

        private ValueTask<TResponse> Continue(SharpLinkRetryDecision decision)
        {
            var retry = client.RunUnaryRetryLoopAsync(method, request, requestCodec, responseCodec,
                control, metricIdentity, cancellationToken, _selection, _outcome, decision);
            _outcome = null;
            return retry;
        }
    }
}
