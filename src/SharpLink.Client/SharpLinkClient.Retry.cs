namespace SharpLink.Client;

internal sealed partial class SharpLinkClient
{
    // One selection rule for direct, observed and intercepted terminals. Preserve
    // the captured generation; an unprepared invocation cannot acquire a binding
    // by retrying.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool HasEnabledUnaryRetryGeneration(
        in RpcMethodDescriptor method, ref ResolvedCallControl control)
    {
        if (!method.IsIdempotent)
            return false;

        // The common disabled case already carries an immutable captured
        // generation. Do not inspect the prepared site or recapture policy
        // for that one-attempt call.
        var generation = control.RetryGeneration;
        if (generation is { Enabled: false } ||
            ReferenceEquals(control.SiteForDispatch, PreparedBindingSite.Unprepared))
            return false;

        if (generation is not null)
            return true;
        generation = CaptureRetryGeneration();
        if (!generation.Enabled)
            return false;
        control = control with { RetryGeneration = generation };
        return true;
    }

    private ValueTask<TResponse> InvokeUnaryWithOptionalRetryAsync<TRequest, TResponse>(
        RpcMethodDescriptor method,
        TRequest request,
        IRpcCodec<TRequest> requestCodec,
        IRpcCodec<TResponse> responseCodec,
        ResolvedCallControl control,
        CancellationToken cancellationToken,
        RpcMetricIdentity? metricIdentity = null)
        => HasEnabledUnaryRetryGeneration(in method, ref control)
            ? InvokeSelectedUnaryRetryAsync(method, request, requestCodec, responseCodec, control, metricIdentity, cancellationToken)
            : InvokeUnaryCoreAsync(method, request, requestCodec, responseCodec, control, cancellationToken);

    // Only enabled retry returns an internal pooled loop result that must always
    // be consumed, even if completion won before handoff. Keep this special
    // handoff outside the one-attempt dispatcher and keep logical release once.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private ValueTask<TResponse> InvokeDirectUnaryRetryAndCompleteAsync<TRequest, TResponse>(
        in RpcMethodDescriptor method,
        in TRequest request,
        IRpcCodec<TRequest> requestCodec,
        IRpcCodec<TResponse> responseCodec,
        in ResolvedCallControl control,
        CancellationToken cancellationToken)
    {
        if (CanUseFastRetryAttempt1<TRequest, TResponse>(in control))
        {
            return InvokeUnaryRetryFastAttempt1Async(
                method, request, requestCodec, responseCodec, control,
                metricIdentity: null, cancellationToken, releaseLogicalInvocation: true);
        }

        var invocation = InvokeSelectedUnaryRetryAsync(
            method, request, requestCodec, responseCodec, control, metricIdentity: null, cancellationToken);
        return typeof(TResponse).IsCollectible
            ? AwaitLogicalInvocationAsync(invocation)
            : UnaryCompletionObserver<TResponse>.ObserveLogical(invocation, this, consumeCompleted: true);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool CanUseFastRetryAttempt1<TRequest, TResponse>(in ResolvedCallControl control)
        => !typeof(TRequest).IsCollectible && !typeof(TResponse).IsCollectible &&
           (control.TelemetryDetailMode != SharpLinkTelemetryDetailMode.Detailed ||
            !SharpLinkTelemetry.ClientActivitySource.HasListeners());

    private ValueTask<TResponse> InvokeSelectedUnaryRetryAsync<TRequest, TResponse>(
        RpcMethodDescriptor method, TRequest request, IRpcCodec<TRequest> requestCodec,
        IRpcCodec<TResponse> responseCodec, ResolvedCallControl control, RpcMetricIdentity? metricIdentity,
        CancellationToken cancellationToken)
    {
        if (CanUseFastRetryAttempt1<TRequest, TResponse>(in control))
        {
            return InvokeUnaryRetryFastAttempt1Async(
                method, request, requestCodec, responseCodec, control,
                metricIdentity, cancellationToken, releaseLogicalInvocation: false);
        }

        return control.Deadline.HasValue && cancellationToken.CanBeCanceled &&
               control.RetryGeneration!.Settings.MaxAttempts > 2
            ? InvokeUnaryWithRetryAsync<TRequest, TResponse, RepeatedTimedRetryCancellation>(
                method, request, requestCodec, responseCodec, control, metricIdentity,
                new RepeatedTimedRetryCancellation(cancellationToken))
            : InvokeUnaryWithRetryAsync<TRequest, TResponse, SingleRetryCancellation>(
                method, request, requestCodec, responseCodec, control, metricIdentity,
                new SingleRetryCancellation(cancellationToken));
    }

    private ValueTask<TResponse> ContinueSelectedUnaryRetryAsync<TRequest, TResponse>(
        RpcMethodDescriptor method,
        TRequest request,
        IRpcCodec<TRequest> requestCodec,
        IRpcCodec<TResponse> responseCodec,
        ResolvedCallControl control,
        RpcMetricIdentity? metricIdentity,
        CancellationToken cancellationToken,
        EndpointRetrySelectionState selection,
        AttemptOutcomeState? outcome,
        SharpLinkRetryDecision firstDecision,
        bool releaseLogicalInvocation)
        => control.Deadline.HasValue && cancellationToken.CanBeCanceled &&
           control.RetryGeneration!.Settings.MaxAttempts > 2
            ? ContinueUnaryWithRetryAsync<TRequest, TResponse, RepeatedTimedRetryCancellation>(
                method, request, requestCodec, responseCodec, control, metricIdentity,
                new RepeatedTimedRetryCancellation(cancellationToken),
                selection, outcome, firstDecision, releaseLogicalInvocation)
            : ContinueUnaryWithRetryAsync<TRequest, TResponse, SingleRetryCancellation>(
                method, request, requestCodec, responseCodec, control, metricIdentity,
                new SingleRetryCancellation(cancellationToken),
                selection, outcome, firstDecision, releaseLogicalInvocation);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private async ValueTask<TResponse> ContinueUnaryWithRetryAsync<TRequest, TResponse, TCancellation>(
        RpcMethodDescriptor method,
        TRequest request,
        IRpcCodec<TRequest> requestCodec,
        IRpcCodec<TResponse> responseCodec,
        ResolvedCallControl control,
        RpcMetricIdentity? metricIdentity,
        TCancellation cancellation,
        EndpointRetrySelectionState selection,
        AttemptOutcomeState? outcome,
        SharpLinkRetryDecision decision,
        bool releaseLogicalInvocation)
        where TCancellation : struct, IRetryCancellation
    {
        try
        {
            var attempt = 1;
            while (true)
            {
                if (attempt > 1)
                {
                    cancellation.Caller.ThrowIfCancellationRequested();
                    EnsureLogicalCallProgress(control);
                    if (outcome is not null)
                        outcome.ResetForRetryAttempt();
                    else
                        SharpLinkTelemetry.RecordClientAttempt();

                    var attemptScope = StartClientAttemptTelemetry(control, method, attempt, metricIdentity);
                    var eligibleBuiltinDeferral = outcome is not null &&
                        attempt < control.RetryGeneration!.Settings.MaxAttempts &&
                        control.RetryGeneration!.Policy is null && !attemptScope.HasActivity &&
                        ReferenceEquals(_runtimeContext.TimeProvider, TimeProvider.System);
                    var deferAdmissionDenial = _endpointAdmissionPolicy is not null && eligibleBuiltinDeferral &&
                        (_cluster is null || control.SiteForDispatch.IsBalanced);
                    try
                    {
                        var invocation = InvokeUnaryRetryAttemptAsync(
                            method,
                            method.MethodId, method.HasResponsePayload,
                            request, requestCodec, responseCodec, control, ref selection, outcome, cancellation.Caller,
                            deferAdmissionDenial,
                            eligibleBuiltinDeferral && CanRetryByDefault(SharpLinkErrorCode.Unavailable));
                        if (invocation is { } pending)
                        {
                            var response = await pending.ConfigureAwait(false);
                            EnsureLogicalCallProgress(control);
                            if (outcome?.TryConsumeBuiltinWireRetry() == true)
                                goto ReportedWireUnavailable;
                            attemptScope.Complete();
                            return response;
                        }
                    }
                    catch (OperationCanceledException exception)
                    {
                        attemptScope.Complete(exception);
                        throw;
                    }
                    catch (Exception exception) when (exception is not OperationCanceledException)
                    {
                        attemptScope.Complete(exception);
                        if (exception is SharpLinkException { Code: SharpLinkErrorCode.DeadlineExceeded })
                            _ = control.LogicalCall?.TryClaimDeadline();
                        EnsureLogicalCallProgress(control);

                        if (attempt == control.RetryGeneration!.Settings.MaxAttempts)
                            throw;

                        decision = DecideRetryAfterAttemptFailure(attempt, GetErrorCode(exception), outcome, control.RetryGeneration!, control);
                        if (!decision.ShouldRetry)
                            throw;
                        goto RetryAccepted;
                    }

                    EnsureLogicalCallProgress(control);
                    decision = DecideRetryAfterAttemptFailure(
                        attempt, SharpLinkErrorCode.Unavailable, outcome, control.RetryGeneration!, control);
                    if (!decision.ShouldRetry)
                        throw _cluster is null
                            ? CreateFixedAdmissionRejection()
                            : CreateUnadmittedClusterException();
                    goto RetryAccepted;

                ReportedWireUnavailable:
                    decision = DecideRetryAfterAttemptFailure(
                        attempt, SharpLinkErrorCode.Unavailable, outcome, control.RetryGeneration!, control);
                }

            RetryAccepted:
                SharpLinkTelemetry.RecordClientRetry();
                if (decision.Delay < TimeSpan.Zero)
                {
                    throw new SharpLinkException(
                        SharpLinkErrorCode.FailedPrecondition,
                        "The retry policy returned a negative delay.");
                }
                var delay = decision.Delay;
                if (outcome?.RetryAfter is { } admissionDelay && admissionDelay > delay)
                    delay = admissionDelay;
                if (delay != TimeSpan.Zero)
                {
                    if (!control.Deadline.HasValue)
                        await DelayUntimedRetryAsync(delay, cancellation.Caller).ConfigureAwait(false);
                    else if (!await cancellation.WaitWithDeadlineAsync(
                                 this, delay, control.Deadline,
                                 TCancellation.CanRetain && attempt == control.RetryGeneration!.Settings.MaxAttempts - 1)
                             .ConfigureAwait(false))
                        throw CreateDeadlineExceededException();
                }
                if (TCancellation.CanRetain && attempt == control.RetryGeneration!.Settings.MaxAttempts - 1)
                    cancellation.Release();
                EnsureLogicalCallProgress(control);
                if (++attempt > control.RetryGeneration!.Settings.MaxAttempts)
                    break;
            }

            throw new SharpLinkException(SharpLinkErrorCode.Internal, "Retry exhausted without an attempt result.");
        }
        finally
        {
            try { cancellation.Release(); }
            finally
            {
                try { (outcome as RetryAttemptOutcomeState)?.Release(); }
                finally
                {
                    if (releaseLogicalInvocation)
                        ReleaseDirectLogicalInvocation();
                }
            }
        }
    }

    // Separate value-type shapes leave the ordinary loop with only its original caller token.
    [MethodImpl(MethodImplOptions.NoInlining)]
    [AsyncMethodBuilder(typeof(CollectibleAwarePoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<TResponse> InvokeUnaryWithRetryAsync<TRequest, TResponse, TCancellation>(
        RpcMethodDescriptor method, TRequest request, IRpcCodec<TRequest> requestCodec,
        IRpcCodec<TResponse> responseCodec, ResolvedCallControl control, RpcMetricIdentity? metricIdentity,
        TCancellation cancellation) where TCancellation : struct, IRetryCancellation
    {
        EndpointRetrySelectionState selection = default;
        AttemptOutcomeState? outcome = null;
        try
        {
            for (var attempt = 1; attempt <= control.RetryGeneration!.Settings.MaxAttempts; attempt++)
            {
                cancellation.Caller.ThrowIfCancellationRequested();
                EnsureLogicalCallProgress(control);
                if (outcome is not null)
                {
                    outcome.ResetForRetryAttempt();
                }
                else if (control.RetryGeneration!.Policy is not null)
                {
                    outcome = _endpointAdmissionPolicy is null
                        ? RentRetryAttemptOutcome(method)
                        : new AttemptOutcomeState(this, method);
                }
                else if (_endpointAdmissionPolicy is not null)
                {
                    outcome = new AttemptOutcomeState(this, method);
                }
                else if (control.RetryGeneration!.Settings.MaxAttempts > 1 &&
                    CanRetryByDefault(SharpLinkErrorCode.Unavailable))
                {
                    outcome = RentRetryAttemptOutcome(method);
                }
                else
                {
                    SharpLinkTelemetry.RecordClientAttempt();
                }
                var attemptScope = StartClientAttemptTelemetry(control, method, attempt, metricIdentity);
                var eligibleBuiltinDeferral = outcome is not null &&
                    attempt < control.RetryGeneration!.Settings.MaxAttempts &&
                    control.RetryGeneration!.Policy is null && !attemptScope.HasActivity &&
                    ReferenceEquals(_runtimeContext.TimeProvider, TimeProvider.System);
                var deferAdmissionDenial = _endpointAdmissionPolicy is not null && eligibleBuiltinDeferral &&
                    (_cluster is null || control.SiteForDispatch.IsBalanced);
                SharpLinkRetryDecision decision;
                try
                {
                    var invocation = InvokeUnaryRetryAttemptAsync(
                        method,
                        method.MethodId, method.HasResponsePayload,
                        request, requestCodec, responseCodec, control, ref selection, outcome, cancellation.Caller,
                        deferAdmissionDenial,
                        eligibleBuiltinDeferral && CanRetryByDefault(SharpLinkErrorCode.Unavailable));
                    if (invocation is { } pending)
                    {
                        var response = await pending.ConfigureAwait(false);
                        EnsureLogicalCallProgress(control);
                        if (outcome?.TryConsumeBuiltinWireRetry() == true)
                            goto ReportedWireUnavailable;
                        attemptScope.Complete();
                        return response;
                    }
                }
                catch (OperationCanceledException exception)
                {
                    attemptScope.Complete(exception);
                    throw;
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    attemptScope.Complete(exception);
                    if (exception is SharpLinkException { Code: SharpLinkErrorCode.DeadlineExceeded })
                        _ = control.LogicalCall?.TryClaimDeadline();
                    EnsureLogicalCallProgress(control);

                    if (attempt == control.RetryGeneration!.Settings.MaxAttempts)
                        throw;

                    decision = DecideRetryAfterAttemptFailure(attempt, GetErrorCode(exception), outcome, control.RetryGeneration!, control);
                    if (!decision.ShouldRetry)
                        throw;
                    goto RetryAccepted;
                }

                // A policy-only denial owned no physical attempt. The built-in Retry
                // policy classifies Unavailable without materializing the intermediate error.
                EnsureLogicalCallProgress(control);
                decision = DecideRetryAfterAttemptFailure(
                    attempt, SharpLinkErrorCode.Unavailable, outcome, control.RetryGeneration!, control);
                if (!decision.ShouldRetry)
                    throw _cluster is null
                        ? CreateFixedAdmissionRejection()
                        : CreateUnadmittedClusterException();
                goto RetryAccepted;

            ReportedWireUnavailable:
                // Arming used this captured built-in generation and the same deterministic
                // eligibility predicate, so a reported nonfinal Unavailable cannot be vetoed.
                decision = DecideRetryAfterAttemptFailure(
                    attempt, SharpLinkErrorCode.Unavailable, outcome, control.RetryGeneration!, control);

            RetryAccepted:
                SharpLinkTelemetry.RecordClientRetry();
                if (decision.Delay < TimeSpan.Zero)
                {
                    throw new SharpLinkException(
                        SharpLinkErrorCode.FailedPrecondition,
                        "The retry policy returned a negative delay.");
                }
                var delay = decision.Delay;
                if (outcome?.RetryAfter is { } admissionDelay && admissionDelay > delay)
                    delay = admissionDelay;
                if (delay != TimeSpan.Zero)
                {
                    if (!control.Deadline.HasValue)
                        await DelayUntimedRetryAsync(delay, cancellation.Caller).ConfigureAwait(false);
                    else if (!await cancellation.WaitWithDeadlineAsync(
                                 this, delay, control.Deadline,
                                 TCancellation.CanRetain && attempt == control.RetryGeneration!.Settings.MaxAttempts - 1)
                             .ConfigureAwait(false))
                        throw CreateDeadlineExceededException();
                }
                if (TCancellation.CanRetain && attempt == control.RetryGeneration!.Settings.MaxAttempts - 1)
                    cancellation.Release();
                EnsureLogicalCallProgress(control);
            }

            throw new SharpLinkException(SharpLinkErrorCode.Internal, "Retry exhausted without an attempt result.");
        }
        finally
        {
            try { cancellation.Release(); }
            finally { (outcome as RetryAttemptOutcomeState)?.Release(); }
        }
    }

    internal static SharpLinkTelemetry.AttemptScope StartClientAttemptTelemetry(
        in ResolvedCallControl control,
        RpcMethodDescriptor method,
        int attempt,
        RpcMetricIdentity? metricIdentity = null)
        => control.TelemetryDetailMode == SharpLinkTelemetryDetailMode.Detailed
            ? SharpLinkTelemetry.StartClientAttempt(method, attempt, metricIdentity)
            : default;

    internal static void EnsureLogicalCallProgress(in ResolvedCallControl control)
    {
        if (control.LogicalCall is { } logicalCall)
        {
            // A shared logical call is only allocated together with a resolved deadline and the
            // time provider that produced it; every copy of the control preserves both.
            if (!logicalCall.TryEnterProgress(control.Deadline, control.TimeProvider!))
                throw CreateDeadlineExceededException();
            return;
        }

        if (IsDeadlineElapsed(control))
            throw CreateDeadlineExceededException();
    }

    private static bool IsDeadlineElapsed(in ResolvedCallControl control)
        => control is { Deadline.HasValue: true, TimeProvider: { } provider }
           && control.Deadline.IsExpired(provider);

    internal static Exception ArbitrateLogicalCallFailure(
        in ResolvedCallControl control,
        Exception exception)
    {
        if (exception is SharpLinkException { Code: SharpLinkErrorCode.DeadlineExceeded })
            _ = control.LogicalCall?.TryClaimDeadline();

        if (control.LogicalCall is { } logicalCall)
        {
            return logicalCall.TryEnterProgress(control.Deadline, control.TimeProvider!)
                ? exception
                : CreateDeadlineExceededException();
        }

        return IsDeadlineElapsed(control) ? CreateDeadlineExceededException() : exception;
    }

    private static SharpLinkRetryDecision DecideRetryAfterAttemptFailure(
        int attempt, SharpLinkErrorCode? code, AttemptOutcomeState? outcome,
        ClientRetryGeneration generation, in ResolvedCallControl control)
    {
        SharpLinkRetryDecision decision;
        try
        {
            decision = outcome is null
                ? EvaluateDefaultRetryDecision(attempt, code, generation.Settings)
                : EvaluateRetryDecision(outcome.CreateRetryContext(attempt, code), generation);
        }
        catch
        {
            EnsureLogicalCallProgress(control);
            throw;
        }
        EnsureLogicalCallProgress(control);
        return decision;
    }

    private static SharpLinkRetryDecision EvaluateRetryDecision(
        in SharpLinkRetryContext context,
        ClientRetryGeneration generation)
    {
        if (generation.Policy is { } policy)
        {
            try
            {
                return policy.Evaluate(context);
            }
            catch (Exception exception)
            {
                throw new SharpLinkException(
                    SharpLinkErrorCode.FailedPrecondition,
                    "The retry policy failed.",
                    exception);
            }
        }

        return EvaluateDefaultRetryDecision(context.Attempt, context.ErrorCode, generation.Settings);
    }

    private static SharpLinkRetryDecision EvaluateDefaultRetryDecision(
        int attempt,
        SharpLinkErrorCode? errorCode,
        ClientRetrySettings settings)
    {
        return CanRetryByDefault(errorCode)
            ? new SharpLinkRetryDecision(true, GetRetryDelay(attempt, settings))
            : default;
    }

    private static bool CanRetryByDefault(SharpLinkErrorCode? errorCode)
        => errorCode is SharpLinkErrorCode.Unavailable or SharpLinkErrorCode.ConnectionClosed;

    private static TimeSpan GetRetryDelay(int completedAttempt, ClientRetrySettings settings)
    {
        var ticks = settings.InitialBackoff.Ticks;
        for (var index = 1; index < completedAttempt && ticks < settings.MaxBackoff.Ticks; index++)
            ticks = Math.Min(ticks > long.MaxValue / 2 ? long.MaxValue : ticks * 2, settings.MaxBackoff.Ticks);
        if (ticks == 0 || settings.JitterRatio == 0)
            return TimeSpan.FromTicks(ticks);

        var multiplier = 1 - settings.JitterRatio + Random.Shared.NextDouble() * settings.JitterRatio * 2;
        var jitteredTicks = ticks * multiplier;
        var clampedTicks = jitteredTicks >= settings.MaxBackoff.Ticks
            ? settings.MaxBackoff.Ticks
            : (long)jitteredTicks;
        return TimeSpan.FromTicks(clampedTicks);
    }

    private ValueTask<TResponse>? InvokeUnaryRetryAttemptAsync<TRequest, TResponse>(
        RpcMethodDescriptor method,
        long methodId,
        bool hasResponsePayload,
        TRequest request,
        IRpcCodec<TRequest> requestCodec,
        IRpcCodec<TResponse> responseCodec,
        ResolvedCallControl control,
        scoped ref EndpointRetrySelectionState selection,
        AttemptOutcomeState? outcome,
        CancellationToken cancellationToken,
        bool deferAdmissionDenial,
        bool armBuiltinWireRetry)
    {
        ClientConnection? connection = null;
        try
        {
            EnsureLogicalCallProgress(control);
            var selectionState = new Span<EndpointRetrySelectionState>(ref selection);
            // A prepared fixed or balanced call may defer only the ordinary admission denial.
            connection = deferAdmissionDenial && _cluster is { } cluster
                ? cluster.GetReadyConnection(method, selectionState, outcome, prepared: control.SiteForDispatch,
                    deferAdmissionDenial: true)
                : GetReadyConnectionOrAdmissionDenial(
                    method, selectionState, outcome, control.SiteForDispatch, deferAdmissionDenial);
            if (connection is null)
            {
                EnsureLogicalCallProgress(control);
                return null;
            }
            try
            {
                EnsureLogicalCallProgress(control);
            }
            catch
            {
                connection.ReleaseCallAdmissionReservation();
                throw;
            }

            if (armBuiltinWireRetry)
                outcome!.ArmBuiltinWireRetry();

            RpcRequestOperation<TResponse> operation;
            long requestId;
            try
            {
                operation = connection.PendingCalls.Rent(
                    responseCodec,
                    PendingCallKind.Unary,
                    control.Deadline,
                    cancellationToken,
                    out requestId,
                    outcome,
                    hasResponsePayload: hasResponsePayload,
                    responseNullable: method.ResponseNullable);
            }
            catch
            {
                connection.ReleaseCallAdmissionReservation();
                throw;
            }

            return StartUnaryCall(
                connection,
                methodId,
                requestId,
                hasResponsePayload,
                request,
                requestCodec,
                operation,
                control,
                cancellationToken);
        }
        catch (Exception exception)
        {
            // The retry loop invokes this helper inside its attempt try block.
            // A synchronous failure needs no failed Task before that catch.
            var failure = ArbitrateLogicalCallFailure(control, exception);
            outcome?.CompleteLocalFailure(failure);
            if (ReferenceEquals(failure, exception))
                throw;
            throw failure;
        }
    }
}
