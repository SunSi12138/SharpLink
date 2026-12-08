namespace SharpLink.Client;

internal sealed partial class SharpLinkClient
{
    // One selection rule for direct, observed and intercepted terminals. Preserve
    // the captured generation; an unprepared invocation cannot acquire a binding
    // by retrying.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ClientRetryGeneration? GetEnabledUnaryRetryGeneration(
        in RpcMethodDescriptor method, in ResolvedCallControl control)
    {
        if (!method.IsIdempotent)
            return null;

        // The common disabled case already carries an immutable captured
        // generation. Do not inspect the prepared site or recapture policy
        // for that one-attempt call.
        var generation = control.RetryGeneration;
        if (generation is { Enabled: false } ||
            ReferenceEquals(control.SiteForDispatch, NStudyPreparedSite.Unprepared))
            return null;

        if (generation is not null)
            return generation;
        generation = CaptureRetryGeneration();
        return generation.Enabled ? generation : null;
    }

    private ValueTask<TResponse> InvokeUnaryWithOptionalRetryAsync<TRequest, TResponse>(
        RpcMethodDescriptor method,
        TRequest request,
        IRpcCodec<TRequest> requestCodec,
        IRpcCodec<TResponse> responseCodec,
        ResolvedCallControl control,
        CancellationToken cancellationToken)
    {
        var generation = GetEnabledUnaryRetryGeneration(in method, in control);
        return generation is null
            ? InvokeUnaryCoreAsync(method, request, requestCodec, responseCodec, control, cancellationToken)
            : InvokeUnaryWithRetryAsync(method, request, requestCodec, responseCodec, control, generation, cancellationToken);
    }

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
        ClientRetryGeneration generation,
        CancellationToken cancellationToken)
    {
        var invocation = InvokeUnaryWithRetryAsync(
            method, request, requestCodec, responseCodec, control, generation, cancellationToken);
        return typeof(TResponse).IsCollectible
            ? AwaitLogicalInvocationAsync(invocation)
            : AwaitPooledLogicalInvocationAsync(invocation);
    }

    // Do not inline the compiler-generated conditional-builder kickoff into
    // the dispatchers. The extra call affects enabled retry only.
    [MethodImpl(MethodImplOptions.NoInlining)]
    [AsyncMethodBuilder(typeof(CollectibleAwarePoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<TResponse> InvokeUnaryWithRetryAsync<TRequest, TResponse>(
        RpcMethodDescriptor method,
        TRequest request,
        IRpcCodec<TRequest> requestCodec,
        IRpcCodec<TResponse> responseCodec,
        ResolvedCallControl control,
        ClientRetryGeneration generation,
        CancellationToken cancellationToken)
    {
        EndpointRetrySelectionState selection = default;
        AttemptOutcomeState? outcome = null;
        try
        {
            for (var attempt = 1; attempt <= generation.Settings.MaxAttempts; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                EnsureLogicalCallProgress(control);
                if (outcome is not null)
                {
                    outcome.ResetForRetryAttempt();
                }
                else if (generation.Policy is not null)
                {
                    outcome = _endpointAdmissionPolicy is null
                        ? RentRetryAttemptOutcome(method)
                        : new AttemptOutcomeState(this, method);
                }
                else if (_endpointAdmissionPolicy is not null)
                {
                    outcome = new AttemptOutcomeState(this, method);
                }
                else
                {
                    SharpLinkTelemetry.RecordClientAttempt();
                }
                var attemptScope = StartClientAttemptTelemetry(control, method, attempt);
                var deferFixedAdmissionRejection = attempt < generation.Settings.MaxAttempts &&
                    generation.Policy is null && !attemptScope.HasActivity &&
                    ReferenceEquals(_runtimeContext.TimeProvider, TimeProvider.System);
                var fixedAdmissionRejected = false;
                SharpLinkRetryDecision decision = default;
                try
                {
                    var invocation = InvokeUnaryRetryAttemptAsync(
                        method,
                        method.MethodId, method.HasResponsePayload,
                        request, requestCodec, responseCodec, control, ref selection, outcome, cancellationToken,
                        deferFixedAdmissionRejection);
                    if (invocation is { } pending)
                    {
                        var response = await pending.ConfigureAwait(false);
                        EnsureLogicalCallProgress(control);
                        attemptScope.Complete();
                        return response;
                    }

                    // Nothing was reserved or sent. The default policy can classify this
                    // local Unavailable directly; no detailed attempt span needs an exception.
                    fixedAdmissionRejected = true;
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

                    if (attempt == generation.Settings.MaxAttempts)
                        throw;

                    decision = DecideAfterAttemptFailure(attempt, GetErrorCode(exception), outcome, generation, control);
                    if (!decision.ShouldRetry)
                        throw;
                }

                if (fixedAdmissionRejected)
                {
                    EnsureLogicalCallProgress(control);
                    decision = DecideAfterAttemptFailure(attempt, SharpLinkErrorCode.Unavailable, outcome, generation, control);
                    if (!decision.ShouldRetry)
                        throw CreateFixedAdmissionRejection();
                }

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
                if (delay == TimeSpan.Zero)
                {
                    EnsureLogicalCallProgress(control);
                    continue;
                }

                await DelayForRetryOrAdmissionAsync(
                    delay, control.Deadline, cancellationToken).ConfigureAwait(false);
                EnsureLogicalCallProgress(control);
            }

            throw new SharpLinkException(SharpLinkErrorCode.Internal, "Retry exhausted without an attempt result.");
        }
        finally
        {
            (outcome as RetryAttemptOutcomeState)?.Release();
        }
    }

    internal static SharpLinkTelemetry.AttemptScope StartClientAttemptTelemetry(
        in ResolvedCallControl control,
        RpcMethodDescriptor method,
        int attempt)
        => control.TelemetryDetailMode == SharpLinkTelemetryDetailMode.Detailed
            ? SharpLinkTelemetry.StartClientAttempt(method, attempt)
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

    private static SharpLinkRetryDecision DecideAfterAttemptFailure(
        int attempt, SharpLinkErrorCode? errorCode, AttemptOutcomeState? outcome,
        ClientRetryGeneration generation, in ResolvedCallControl control)
    {
        SharpLinkRetryDecision decision;
        try
        {
            decision = outcome is null
                ? EvaluateDefaultRetryDecision(attempt, errorCode, generation.Settings)
                : EvaluateRetryDecision(outcome.CreateRetryContext(attempt, errorCode), generation);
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
        var retryable = errorCode is SharpLinkErrorCode.Unavailable or SharpLinkErrorCode.ConnectionClosed;
        return retryable
            ? new SharpLinkRetryDecision(true, GetRetryDelay(attempt, settings))
            : default;
    }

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
        bool deferFixedAdmissionRejection)
    {
        ClientConnection? connection = null;
        try
        {
            EnsureLogicalCallProgress(control);
            connection = GetReadyConnection(method, new Span<EndpointRetrySelectionState>(ref selection),
                outcome, control.SiteForDispatch, deferFixedAdmissionRejection);
            if (connection is null)
                return null;

            try
            {
                EnsureLogicalCallProgress(control);
            }
            catch
            {
                connection.ReleaseCallAdmissionReservation();
                throw;
            }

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
