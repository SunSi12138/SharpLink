namespace SharpLink.Client;

internal sealed partial class SharpLinkClient
{
    internal ValueTask<TResponse> InvokeUnary<TRequest, TResponse>(RpcMethodDescriptor method,
        in TRequest request, IRpcCodec<TRequest> requestCodec, IRpcCodec<TResponse> responseCodec,
        SharpLinkMetadata? metadata, CancellationToken cancellationToken, NStudyPreparedSite prepared,
        in SharpLinkCallContextValue parent = default, RpcMetricIdentity? metricIdentity = null)
    {
        ArgumentNullException.ThrowIfNull(requestCodec);
        ArgumentNullException.ThrowIfNull(responseCodec);
        cancellationToken.ThrowIfCancellationRequested();
        RequireNStudyShape(method);
        var interceptors = CaptureInterceptorGenerationForInvocation();
        var control = ResolveCallControlForInvocation(
            method, metadata, includeClientDefault: true, interceptors, in parent, metricIdentity) with
        { PreparedSite = prepared };
        var telemetryEnabled = SharpLinkTelemetry.ClientCallsEnabled;
        Interlocked.Increment(ref _activeLogicalInvocations);
        // A bare one-attempt Unary releases its logical count with the pending result.
        // A prepared idempotent call can use that path with its captured disabled generation.
        if (!telemetryEnabled && interceptors.Count == 0 && _endpointAdmissionPolicy is null &&
            (!method.IsIdempotent ||
             (control.RetryGeneration is { Enabled: false } &&
              !ReferenceEquals(control.SiteForDispatch, NStudyPreparedSite.Unprepared))))
            return InvokeUnaryCoreAsync(method, request, requestCodec, responseCodec, control, cancellationToken,
                completeLogicalWithResult: true);
        try
        {
            ValueTask<TResponse> invocation;
            if (telemetryEnabled)
                invocation = StartObservedUnary(method, request, requestCodec, responseCodec, interceptors, control, cancellationToken, metricIdentity)
                    .GetAwaiter().GetResult();
            else if (interceptors.Count != 0)
            {
                var poolChain = CanPoolUnaryInterceptorChain<TRequest, TResponse>(
                    control.Deadline, _runtimeContext.TimeProvider);
                invocation = InvokeUnaryInterceptedAsync(method, request, requestCodec, responseCodec,
                    interceptors, control, cancellationToken, poolChain);
                // CompleteLogicalInvocation may return an already-completed
                // invocation directly. Consume the new inner pooled frame
                // here in both cases. Keep the ordinary completed observer
                // for synchronous results/errors; pending public results
                // retain the existing pooled logical observer policy.
                if (poolChain)
                    return invocation.IsCompleted
                        ? AwaitLogicalInvocationAsync(invocation)
                        : AwaitPooledLogicalInvocationAsync(invocation);
            }
            else if (GetEnabledUnaryRetryGeneration(in method, in control) is { } generation)
                return InvokeDirectUnaryRetryAndCompleteAsync(
                    in method, in request, requestCodec, responseCodec, in control, generation, cancellationToken);
            else
                invocation = InvokeUnaryCoreAsync(method, request, requestCodec, responseCodec, control, cancellationToken);
            return CompleteLogicalInvocation(invocation);
        }
        catch
        {
            Interlocked.Decrement(ref _activeLogicalInvocations);
            throw;
        }
    }

    internal ValueTask InvokeOneWay<TRequest, TStreams>(RpcMethodDescriptor method,
        in TRequest request, IRpcCodec<TRequest> requestCodec, in TStreams streams, SharpLinkMetadata? metadata,
        CancellationToken cancellationToken, NStudyPreparedSite prepared, RpcMetricIdentity? metricIdentity = null)
        where TStreams : struct, IRpcClientStreamWriter
    {
        ArgumentNullException.ThrowIfNull(requestCodec);
        cancellationToken.ThrowIfCancellationRequested();
        RequireNStudyShape(method);
        var interceptors = CaptureInterceptorGenerationForInvocation();
        var control = ResolveCallControlForInvocation(
            method, metadata, includeClientDefault: false, interceptors, metricIdentity: metricIdentity) with
        { PreparedSite = prepared };
        var telemetryEnabled = SharpLinkTelemetry.ClientCallsEnabled;
        Interlocked.Increment(ref _activeLogicalInvocations);
        // Plain OneWay already owns the caller's terminal decision. Let its
        // existing async frame also release logical accounting.
        if (!telemetryEnabled && interceptors.Count == 0 && !method.HasClientStreams)
            return InvokeOneWayPlainCoreAsync(method, request, requestCodec, control, cancellationToken,
                completeLogicalWithResult: true);

        try
        {
            ValueTask invocation;
            if (telemetryEnabled)
                invocation = StartObservedOneWay(method, request, requestCodec, streams, interceptors, control, cancellationToken, metricIdentity)
                    .GetAwaiter().GetResult();
            else if (interceptors.Count != 0)
                invocation = InvokeOneWayInterceptedAsync(method, request, requestCodec, streams, interceptors, control, cancellationToken);
            else
                invocation = InvokeOneWayCoreAsync(method, request, requestCodec, streams, control, cancellationToken);
            return CompleteLogicalInvocation(invocation);
        }
        catch
        {
            Interlocked.Decrement(ref _activeLogicalInvocations);
            throw;
        }
    }

    internal ValueTask<TResponse> InvokeClientStreaming<TRequest, TResponse, TStreams>(RpcMethodDescriptor method,
        in TRequest request, IRpcCodec<TRequest> requestCodec, IRpcCodec<TResponse> responseCodec, in TStreams streams,
        SharpLinkMetadata? metadata, CancellationToken cancellationToken, NStudyPreparedSite prepared,
        SharpLinkClientStreamModuleLeaseOwner? producerLifetime, RpcMetricIdentity? metricIdentity = null)
        where TStreams : struct, IRpcClientStreamWriter
    {
        ArgumentNullException.ThrowIfNull(requestCodec);
        ArgumentNullException.ThrowIfNull(responseCodec);
        cancellationToken.ThrowIfCancellationRequested();
        RequireNStudyShape(method);
        var interceptors = CaptureInterceptorGenerationForInvocation();
        var control = ResolveCallControlForInvocation(
            method, metadata, includeClientDefault: false, interceptors, metricIdentity: metricIdentity)
            with
        { PreparedSite = prepared, InputLifetime = producerLifetime };
        Interlocked.Increment(ref _activeLogicalInvocations);
        try
        {
            ValueTask<TResponse> invocation;
            if (SharpLinkTelemetry.ClientCallsEnabled)
                invocation = StartObservedClientStreaming(method, request, requestCodec, responseCodec, streams, interceptors, control, cancellationToken, metricIdentity)
                    .GetAwaiter().GetResult();
            else if (interceptors.Count != 0)
                invocation = InvokeClientStreamingInterceptedAsync(method, request, requestCodec, responseCodec, streams, interceptors, control, cancellationToken);
            else
            {
                invocation = InvokeClientStreamingCoreAsync(method, request, requestCodec, responseCodec, streams, control, cancellationToken);
                // The core can have suspended and published its pooled source by now.
                // Consume that source inside the logical observer even on the completed path.
                return invocation.IsCompleted || typeof(TResponse).IsCollectible
                    ? AwaitLogicalInvocationAsync(invocation)
                    : AwaitPooledLogicalInvocationAsync(invocation);
            }
            return CompleteLogicalInvocation(invocation);
        }
        catch
        {
            Interlocked.Decrement(ref _activeLogicalInvocations);
            throw;
        }
    }

    internal IAsyncEnumerable<TResponse> InvokeServerStreamingResolved<TRequest, TResponse>(
        RpcMethodDescriptor method,
        in TRequest request,
        IRpcCodec<TRequest> requestCodec,
        IRpcCodec<TResponse> responseCodec,
        ClientInterceptorGeneration interceptors,
        ResolvedCallControl control,
        CancellationToken cancellationToken = default, RpcMetricIdentity? metricIdentity = null)
    {
        ArgumentNullException.ThrowIfNull(requestCodec);
        ArgumentNullException.ThrowIfNull(responseCodec);
        ArgumentNullException.ThrowIfNull(interceptors);
        EnsureLogicalCallProgress(control);
        RequireNStudyShape(method);
        Interlocked.Increment(ref _activeLogicalInvocations);
        try
        {
            IAsyncEnumerable<TResponse> invocation;
            if (SharpLinkTelemetry.ClientCallsEnabled)
                return InvokeServerStreamingWithTelemetry(method, request, requestCodec, responseCodec, interceptors, control, cancellationToken, metricIdentity);
            if (interceptors.Count != 0)
                invocation = InvokeServerStreamingIntercepted(method, request, requestCodec, responseCodec, interceptors, control, cancellationToken);
            else
                invocation = InvokeServerStreamingCore(method, request, requestCodec, responseCodec, control, cancellationToken);
            return CompleteLogicalInvocation(invocation);
        }
        catch
        {
            Interlocked.Decrement(ref _activeLogicalInvocations);
            throw;
        }
    }

    private IAsyncEnumerable<TResponse> InvokeServerStreamingCore<TRequest, TResponse>(
        RpcMethodDescriptor method,
        TRequest request,
        IRpcCodec<TRequest> requestCodec,
        IRpcCodec<TResponse> responseCodec,
        ResolvedCallControl control,
        CancellationToken cancellationToken)
    {
        var owner = control.OutputLifetime;
        var dispatcher = RentGeneratedOutputDispatcher(cancellationToken, responseCodec, method.ResponseNullable, owner,
            out var close);
        try
        {
            TrackFrameworkTask(
                StartServerStreamingInvokerAsync(dispatcher, method, request, requestCodec, control, cancellationToken),
                "ServerStreamingInvoker");
        }
        finally
        {
            if (close is not null)
                owner!.AttachDispatcher(close);
        }
        return dispatcher;
    }

    private static PooledAsyncStreamDispatcher<T> RentGeneratedOutputDispatcher<T>(CancellationToken cancellationToken,
        IRpcCodec<T> responseCodec, bool payloadNullable, NStudyServerOutputLifetime? owner, out Func<ValueTask>? close)
    {
        owner?.ClaimDispatcher();
        try
        {
            var dispatcher = PooledAsyncStreamDispatcher<T>.Rent(cancellationToken, responseCodec, payloadNullable, owner);
            close = owner is null ? null : dispatcher.CapturePhysicalLeaseClose();
            return dispatcher;
        }
        catch { owner?.Dispose(); throw; }
    }

    // The deferred enumerator owns logical-call completion after a successful return.
    internal IAsyncEnumerable<TResponse> BeginDuplexStreamingResolved<TRequest, TResponse, TStreams>(
        RpcMethodDescriptor method,
        in TRequest request,
        IRpcCodec<TRequest> requestCodec,
        IRpcCodec<TResponse> responseCodec,
        in TStreams streams,
        ClientInterceptorGeneration interceptors,
        ResolvedCallControl control,
        CancellationToken cancellationToken = default, RpcMetricIdentity? metricIdentity = null)
        where TStreams : struct, IRpcClientStreamWriter
    {
        ArgumentNullException.ThrowIfNull(requestCodec);
        ArgumentNullException.ThrowIfNull(responseCodec);
        ArgumentNullException.ThrowIfNull(interceptors);
        EnsureLogicalCallProgress(control);
        RequireNStudyShape(method);
        Interlocked.Increment(ref _activeLogicalInvocations);
        try
        {
            if (SharpLinkTelemetry.ClientCallsEnabled)
                return InvokeDuplexStreamingWithTelemetry(method, request, requestCodec, responseCodec, streams, interceptors, control, cancellationToken, metricIdentity);
            if (interceptors.Count != 0)
                return InvokeDuplexStreamingIntercepted(method, request, requestCodec, responseCodec, streams, interceptors, control, cancellationToken);
            return InvokeDuplexStreamingCore(method, request, requestCodec, responseCodec, streams, control, cancellationToken);
        }
        catch
        {
            Interlocked.Decrement(ref _activeLogicalInvocations);
            throw;
        }
    }

    private IAsyncEnumerable<TResponse> InvokeDuplexStreamingCore<TRequest, TResponse, TStreams>(
        RpcMethodDescriptor method,
        TRequest request,
        IRpcCodec<TRequest> requestCodec,
        IRpcCodec<TResponse> responseCodec,
        TStreams streams,
        ResolvedCallControl control,
        CancellationToken cancellationToken)
        where TStreams : struct, IRpcClientStreamWriter
    {
        var owner = control.OutputLifetime;
        var dispatcher = RentGeneratedOutputDispatcher(cancellationToken, responseCodec, method.ResponseNullable, owner,
            out var close);
        try
        {
            TrackFrameworkTask(
                StartDuplexStreamingInvokerAsync(dispatcher, method, request, requestCodec, streams, control, cancellationToken),
                "DuplexStreamingInvoker");
        }
        finally
        {
            if (close is not null)
                owner!.AttachDispatcher(close);
        }
        return dispatcher;
    }

    private ValueTask<TResponse> InvokeUnaryCoreAsync<TRequest, TResponse>(
        RpcMethodDescriptor method,
        TRequest request,
        IRpcCodec<TRequest> requestCodec,
        IRpcCodec<TResponse> responseCodec,
        ResolvedCallControl control,
        CancellationToken cancellationToken,
        bool completeLogicalWithResult = false)
    {
        var logicalTransferred = false;
        try
        {
            var outcome = _endpointAdmissionPolicy is null ? null : new AttemptOutcomeState(this, method);
            if (outcome is null)
                SharpLinkTelemetry.RecordClientAttempt();
            ClientConnection? connection = null;
            var reservationOwned = false;
            try
            {
                // Connection selection is the first step that can block, so the pre-registration
                // checkpoint below is the first place a fresh sample carries new information.
                connection = GetReadyConnection(method, retrySelection: default, outcome, control.SiteForDispatch);
                reservationOwned = true;
                EnsureLogicalCallProgress(control);
                logicalTransferred = completeLogicalWithResult;
                var operation = connection.PendingCalls.Rent(
                    responseCodec,
                    PendingCallKind.Unary,
                    control.Deadline,
                    cancellationToken,
                    out var requestId,
                    outcome,
                    hasResponsePayload: method.HasResponsePayload,
                    responseNullable: method.ResponseNullable,
                    logicalOwner: completeLogicalWithResult ? this : null);
                reservationOwned = false;
                return StartUnaryCall(
                    connection,
                    method.MethodId,
                    requestId,
                    method.HasResponsePayload,
                    request,
                    requestCodec,
                    operation,
                    control,
                    cancellationToken);
            }
            catch (Exception exception)
            {
                if (reservationOwned)
                    connection!.ReleaseCallAdmissionReservation();
                exception = ArbitrateLogicalCallFailure(control, exception);
                outcome?.CompleteLocalFailure(exception);
                return ValueTask.FromException<TResponse>(exception);
            }
        }
        finally
        {
            if (completeLogicalWithResult && !logicalTransferred)
                ReleaseDirectLogicalInvocation();
        }
    }

    private ValueTask<TResponse> StartUnaryCall<TRequest, TResponse>(
        ClientConnection connection,
        long methodId,
        long requestId,
        bool hasResponsePayload,
        TRequest request,
        IRpcCodec<TRequest> requestCodec,
        RpcRequestOperation<TResponse> operation,
        ResolvedCallControl control,
        CancellationToken cancellationToken)
    {
        var flags = hasResponsePayload ? ProtocolV2FrameFlags.HasReturn : ProtocolV2FrameFlags.None;
        if (cancellationToken.CanBeCanceled || control.Deadline.HasValue)
            flags |= ProtocolV2FrameFlags.Cancellable;

        try
        {
            if (connection.PendingCalls.Contains(requestId))
            {
                _ = SendRpcCall(
                    connection.Session,
                    control.SiteForDispatch.RequireRoute(connection),
                    methodId,
                    requestId,
                    flags,
                    request,
                    requestCodec,
                    control.Deadline,
                    control.Metadata,
                    cancellationToken: CancellationToken.None,
                    failureObserver: control.Deadline.HasValue ? connection.PendingCalls : null,
                    publicationTable: connection.PendingCalls);
            }
        }
        catch (Exception exception)
        {
            connection.PendingCalls.TryComplete(requestId, PendingCallCompletionReason.SendFailure, exception);
        }

        return operation.AsValueTask();
    }

    private static SharpLinkException ExpirePublishedPlainOneWay(
        Task? emissionTask,
        ClientConnection connection,
        long requestId,
        ResolvedCallControl control)
    {
        // The accepted frame remains owned by the transport. The direct slot
        // observes the pump result itself; a fallback Task can still fault late.
        if (emissionTask is not null)
            ObserveAbandonedEmission(emissionTask);
        _ = control.LogicalCall?.TryClaimDeadline();
        // This shape has no pending entry to publish Cancel. Its Request was
        // already queued ahead of the Cancel we publish here.
        connection.TrySendDeadlineCancel(requestId);
        return CreateDeadlineExceededException();
    }

    private static void ObserveAbandonedEmission(Task emission)
    {
        if (emission.IsCompleted)
        {
            _ = emission.Exception;
            return;
        }

        _ = emission.ContinueWith(
            static completed => _ = completed.Exception,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously | TaskContinuationOptions.OnlyOnFaulted,
            TaskScheduler.Default);
    }

    private ValueTask InvokeOneWayCoreAsync<TRequest, TStreams>(
        RpcMethodDescriptor method,
        TRequest request,
        IRpcCodec<TRequest> requestCodec,
        TStreams streams,
        ResolvedCallControl control,
        CancellationToken cancellationToken)
        where TStreams : struct, IRpcClientStreamWriter
        => method.HasClientStreams
            ? InvokeOneWayStreamingCoreAsync(method, request, requestCodec, streams, control, cancellationToken)
            : InvokeOneWayPlainCoreAsync(method, request, requestCodec, control, cancellationToken);

    private async ValueTask InvokeOneWayPlainCoreAsync<TRequest>(
        RpcMethodDescriptor method,
        TRequest request,
        IRpcCodec<TRequest> requestCodec,
        ResolvedCallControl control,
        CancellationToken cancellationToken,
        bool completeLogicalWithResult = false)
    {
        try
        {
            var outcome = _endpointAdmissionPolicy is null ? null : new AttemptOutcomeState(this, method);
            if (outcome is null)
                SharpLinkTelemetry.RecordClientAttempt();

            ClientConnection? connection = null;
            var reservationOwned = false;
            try
            {
                EnsureLogicalCallProgress(control);
                connection = GetReadyConnection(method, retrySelection: default, outcome, control.SiteForDispatch);
                reservationOwned = true;
                EnsureLogicalCallProgress(control);
            }
            catch (Exception exception)
            {
                if (reservationOwned)
                    connection!.ReleaseCallAdmissionReservation();
                exception = ArbitrateLogicalCallFailure(control, exception);
                outcome?.CompleteLocalFailure(exception);
                throw exception;
            }

            var flags = ProtocolV2FrameFlags.OneWay;
            if (control.Deadline.HasValue)
                flags |= ProtocolV2FrameFlags.Cancellable;

            long requestId;
            try
            {
                EnsureLogicalCallProgress(control);
                requestId = connection!.PendingCalls.AllocateRequestId();
            }
            catch (Exception exception)
            {
                if (reservationOwned)
                {
                    connection!.ReleaseCallAdmissionReservation();
                    reservationOwned = false;
                }
                exception = ArbitrateLogicalCallFailure(control, exception);
                outcome?.CompleteLocalFailure(exception);
                throw exception;
            }

            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                EnsureLogicalCallProgress(control);
            }
            catch
            {
                if (reservationOwned)
                {
                    connection!.ReleaseCallAdmissionReservation();
                    reservationOwned = false;
                }
                throw;
            }

            var began = connection!.TryBeginUntrackedCall();
            reservationOwned = false;
            if (!began)
            {
                Exception exception = new SharpLinkException(
                    SharpLinkErrorCode.Unavailable,
                    "The selected connection is draining.");
                exception = ArbitrateLogicalCallFailure(control, exception);
                outcome?.CompleteWithoutPending(
                    exception is SharpLinkException { Code: SharpLinkErrorCode.DeadlineExceeded }
                        ? PendingCallCompletionReason.DeadlineExceeded
                        : PendingCallCompletionReason.ConnectionClosed,
                    exception);
                throw exception;
            }

            try
            {
                try
                {
                    var timed = control.Deadline.HasValue;
                    var waiter = timed ? connection.TryReservePlainOneWayDeadlineWaiter(control.Deadline) : null;
                    ValueTask emission;
                    try
                    {
                        emission = SendRpcCall(
                            connection.Session,
                            control.SiteForDispatch.RequireRoute(connection),
                            method.MethodId,
                            requestId,
                            flags,
                            request,
                            requestCodec,
                            control.Deadline,
                            control.Metadata,
                            observeEmission: timed,
                            cancellationToken: CancellationToken.None,
                            publicationTable: null,
                            directCompletion: waiter);
                    }
                    catch
                    {
                        waiter?.SkipWait(frameAccepted: false);
                        throw;
                    }
                    if (timed)
                    {
                        // No pending entry enforces a plain OneWay deadline. Arm
                        // the wait only after the Request has entered the normal FIFO.
                        var emissionTask = waiter is null ? emission.AsTask() : null;
                        var remaining = control.Deadline.GetRemaining(_runtimeContext.TimeProvider);
                        if (remaining <= TimeSpan.Zero)
                        {
                            waiter?.SkipWait(frameAccepted: true);
                            throw ExpirePublishedPlainOneWay(emissionTask, connection, requestId, control);
                        }

                        try
                        {
                            var wait = waiter is not null
                                ? waiter.WaitForAcceptedFrameAsync()
                                : new ValueTask(emissionTask!.WaitAsync(remaining, _runtimeContext.TimeProvider));
                            await wait.ConfigureAwait(false);
                        }
                        catch (TimeoutException)
                        {
                            throw ExpirePublishedPlainOneWay(emissionTask, connection, requestId, control);
                        }
                    }
                    else
                    {
                        await emission.ConfigureAwait(false);
                    }
                    outcome?.CompleteWithoutPending(PendingCallCompletionReason.LocalStreamComplete);
                }
                catch (Exception exception)
                {
                    exception = ArbitrateLogicalCallFailure(control, exception);
                    outcome?.CompleteWithoutPending(
                        exception is SharpLinkException { Code: SharpLinkErrorCode.DeadlineExceeded }
                            ? PendingCallCompletionReason.DeadlineExceeded
                            : PendingCallCompletionReason.SendFailure,
                        exception);
                    throw exception;
                }
            }
            finally
            {
                connection.EndUntrackedCall();
            }
        }
        finally
        {
            if (completeLogicalWithResult)
                ReleaseDirectLogicalInvocation();
        }
    }

    private async ValueTask InvokeOneWayStreamingCoreAsync<TRequest, TStreams>(
        RpcMethodDescriptor method,
        TRequest request,
        IRpcCodec<TRequest> requestCodec,
        TStreams streams,
        ResolvedCallControl control,
        CancellationToken cancellationToken)
        where TStreams : struct, IRpcClientStreamWriter
    {
        var outcome = _endpointAdmissionPolicy is null ? null : new AttemptOutcomeState(this, method);
        if (outcome is null)
            SharpLinkTelemetry.RecordClientAttempt();

        ClientConnection? connection = null;
        var reservationOwned = false;
        try
        {
            EnsureLogicalCallProgress(control);
            connection = GetReadyConnection(method, retrySelection: default, outcome, control.SiteForDispatch);
            reservationOwned = true;
            EnsureLogicalCallProgress(control);
        }
        catch (Exception exception)
        {
            if (reservationOwned)
                connection!.ReleaseCallAdmissionReservation();
            exception = ArbitrateLogicalCallFailure(control, exception);
            outcome?.CompleteLocalFailure(exception);
            throw exception;
        }

        var flags = ProtocolV2FrameFlags.OneWay;
        if (control.Deadline.HasValue || cancellationToken.CanBeCanceled)
            flags |= ProtocolV2FrameFlags.Cancellable;

        PendingRequestLease<RpcEmptyRequest> oneWayStreamLease;
        long requestId;
        try
        {
            EnsureLogicalCallProgress(control);
            oneWayStreamLease = connection!.PendingCalls.RegisterOneWayClientStream(
                control.Deadline, cancellationToken, outcome);
            reservationOwned = false;
            requestId = oneWayStreamLease.Id;
        }
        catch (Exception exception)
        {
            if (reservationOwned)
            {
                connection!.ReleaseCallAdmissionReservation();
                reservationOwned = false;
            }
            exception = ArbitrateLogicalCallFailure(control, exception);
            outcome?.CompleteLocalFailure(exception);
            throw exception;
        }

        var table = connection!.PendingCalls;
        PendingInputProducer? admission = null;
        var sentEof = false;
        try
        {
            admission = table.RetainNStudyProducer(requestId);
            if (admission is not null)
            {
                var streamCancellationToken = admission.Token;
                var emission = SendRpcCall(
                    connection.Session,
                    control.SiteForDispatch.RequireRoute(connection),
                    method.MethodId,
                    requestId,
                    flags,
                    request,
                    requestCodec,
                    control.Deadline,
                    control.Metadata,
                    observeEmission: control.Deadline.HasValue,
                    // The pending call owns producer cancellation and request publication.
                    cancellationToken: streamCancellationToken,
                    publicationTable: table,
                    oneWayInputCount: method.ClientStreamCount);
                await emission.ConfigureAwait(false);
                // No receipt is involved: the exact local head append is sufficient.
                if (table.TryStartNStudyProducer(requestId, admission))
                {
                    await streams.WriteAsync(connection, requestId, streamCancellationToken).ConfigureAwait(false);
                    sentEof = true;
                    table.TryComplete(requestId, PendingCallCompletionReason.LocalStreamComplete);
                }
            }
        }
        catch (Exception exception)
        {
            // Preserve the pending owner's terminal arbitration and observe its lease once.
            table.TryComplete(requestId, PendingCallCompletionReason.SendFailure, exception);
        }
        finally
        {
            if (admission is not null)
            {
                try
                {
                    if (!sentEof && admission.RequestPublished)
                        EndNStudyOneWayInput(connection.Session, requestId, method.ClientStreamCount);
                }
                finally { table.ReleaseNStudyProducer(admission); }
            }
        }

        // Registration may already have completed and removed the pending entry. Its operation
        // still owns that terminal result and must be consumed exactly once to return it to the pool.
        _ = await oneWayStreamLease.Operation.AsValueTask().ConfigureAwait(false);
    }

    private void EndNStudyOneWayInput(RpcSession session, long requestId, int count)
    {
        if (!session.IsConnected)
            return;
        var end = new SharpLinkException(SharpLinkErrorCode.Cancelled, "The OneWay input producer stopped.");
        try
        {
            // Physical writer exit precedes this FIFO tail. Its terminal frames
            // retire discard routes even when the caller's Cancel arrived earlier.
            for (var index = 1; index <= count; index++)
                session.SendClientStreamError(requestId, (ushort)index, end, default,
                    _runtimeContext.TimeProvider, CancellationToken.None);
        }
        catch (Exception exception)
        {
            // Incomplete terminal publication cannot leave remote routes waiting
            // for input. Fail only the affected physical peer.
            session.NotifyDisconnected(exception);
        }
    }

    [AsyncMethodBuilder(typeof(CollectibleAwarePoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<TResponse> InvokeClientStreamingCoreAsync<TRequest, TResponse, TStreams>(
        RpcMethodDescriptor method,
        TRequest request,
        IRpcCodec<TRequest> requestCodec,
        IRpcCodec<TResponse> responseCodec,
        TStreams streams,
        ResolvedCallControl control,
        CancellationToken cancellationToken)
        where TStreams : struct, IRpcClientStreamWriter
    {
        var moduleProducerLifetime = control.InputLifetime;
        var outcome = _endpointAdmissionPolicy is null ? null : new AttemptOutcomeState(this, method);
        if (outcome is null)
            SharpLinkTelemetry.RecordClientAttempt();
        ClientConnection? connection = null;
        var reservationOwned = false;
        long requestId;
        RpcRequestOperation<TResponse> operation;
        try
        {
            EnsureLogicalCallProgress(control);
            connection = GetReadyConnection(method, retrySelection: default, outcome, control.SiteForDispatch);
            reservationOwned = true;
            EnsureLogicalCallProgress(control);
            operation = connection.PendingCalls.Rent(
                responseCodec,
                PendingCallKind.ClientStreaming,
                control.Deadline,
                cancellationToken,
                out requestId,
                outcome,
                hasResponsePayload: method.HasResponsePayload,
                responseNullable: method.ResponseNullable);
            reservationOwned = false;
        }
        catch (Exception exception)
        {
            if (reservationOwned)
                connection!.ReleaseCallAdmissionReservation();
            exception = ArbitrateLogicalCallFailure(control, exception);
            outcome?.CompleteLocalFailure(exception);
            throw exception;
        }
        var flags = method.HasResponsePayload
            ? ProtocolV2FrameFlags.HasReturn | ProtocolV2FrameFlags.Cancellable
            : ProtocolV2FrameFlags.Cancellable;
        var table = connection!.PendingCalls;
        PendingInputProducer? admission = null;
        SharpLinkDynamicModuleLease producerLease = default;
        try
        {
            admission = table.RetainNStudyProducer(requestId);
            if (admission is not null)
            {
                var streamCancellationToken = admission.Token;
                producerLease = moduleProducerLifetime?.TakeLease() ?? default;
                await SendRpcCall(
                    connection.Session,
                    control.SiteForDispatch.RequireRoute(connection),
                    method.MethodId,
                    requestId,
                    flags,
                    request,
                    requestCodec,
                    control.Deadline,
                    control.Metadata,
                    observeEmission: control.Deadline.HasValue,
                    // Same ownership rule as the one-way client-stream shape: this call is owned by
                    // its pending entry, so the emission wait has to observe the token that entry
                    // cancels when it reaches a terminal reason.
                    cancellationToken: streamCancellationToken,
                    publicationTable: connection.PendingCalls,
                    useInputHeadReceipt: true).ConfigureAwait(false);
                var producerTask = RunGeneratedClientStreamsAsync(connection, streams, requestId, admission, producerLease);
                producerLease = default;
                admission = null;
                TrackFrameworkTask(producerTask, "ClientStreamingProducer");
            }
        }
        catch (Exception exception)
        {
            table.TryComplete(requestId, PendingCallCompletionReason.SendFailure, exception);
        }
        finally
        {
            try { producerLease.Dispose(); }
            finally
            {
                if (admission is not null)
                    table.ReleaseNStudyProducer(admission);
            }
        }

        return await operation.AsValueTask().ConfigureAwait(false);
    }

    private async Task RunGeneratedClientStreamsAsync<TStreams>(
        ClientConnection connection,
        TStreams streams,
        long requestId,
        PendingInputProducer admission,
        SharpLinkDynamicModuleLease producerLease)
        where TStreams : struct, IRpcClientStreamWriter
    {
        try
        {
            // The caller must get its result handle without running the synchronously
            // executing prefix of the application's input iterator.
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            if (connection.PendingCalls.TryStartNStudyProducer(requestId, admission))
                await streams.WriteAsync(connection, requestId, admission.Token).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            connection.PendingCalls.TryComplete(requestId, PendingCallCompletionReason.SendFailure, exception);
        }
        finally
        {
            try { producerLease.Dispose(); }
            finally { connection.PendingCalls.ReleaseNStudyProducer(admission); }
        }
    }

    private async Task StartServerStreamingInvokerAsync<TRequest, TResponse>(
        PooledAsyncStreamDispatcher<TResponse> dispatcher,
        RpcMethodDescriptor method,
        TRequest request,
        IRpcCodec<TRequest> requestCodec,
        ResolvedCallControl control,
        CancellationToken cancellationToken)
    {
        var registrationLease = dispatcher.RetainForRegistration();
        ClientConnection? connection = null;
        var requestId = 0L;
        try
        {
            var registration = PrepareGeneratedServerStream(
                dispatcher,
                PendingCallKind.ServerStreaming,
                method,
                control,
                cancellationToken,
                captureTerminalSignal: control.Deadline.HasValue);
            connection = registration.Connection;
            requestId = registration.RequestId;
            try
            {
                await SendRpcCall(
                    connection.Session,
                    control.SiteForDispatch.RequireRoute(connection),
                    method.MethodId,
                    requestId,
                    ProtocolV2FrameFlags.Cancellable,
                    request,
                    requestCodec,
                    control.Deadline,
                    control.Metadata,
                    observeEmission: registration.TerminalSignal is not null,
                    cancellationToken: registration.TerminalSignal?.Token ?? CancellationToken.None,
                    failureObserver: control.Deadline.HasValue && registration.TerminalSignal is null
                        ? connection.PendingCalls
                        : null,
                    publicationTable: connection.PendingCalls).ConfigureAwait(false);
            }
            finally
            {
                registration.TerminalSignal?.StopObservingTerminal();
            }
        }
        catch (Exception exception)
        {
            CompleteFailedGeneratedStream(dispatcher, connection, requestId, exception);
        }
        finally
        {
            dispatcher.ReleaseRegistrationRetention(registrationLease);
        }
    }

    private Task StartDuplexStreamingInvokerAsync<TRequest, TResponse, TStreams>(
        PooledAsyncStreamDispatcher<TResponse> dispatcher,
        RpcMethodDescriptor method,
        in TRequest request,
        IRpcCodec<TRequest> requestCodec,
        in TStreams streams,
        in ResolvedCallControl control,
        CancellationToken cancellationToken)
        where TStreams : struct, IRpcClientStreamWriter
    {
        try
        {
            var registrationLease = dispatcher.RetainForRegistration();
            ClientConnection? connection = null;
            var requestId = 0L;
            PendingInputProducer? admission = null;
            SharpLinkDynamicModuleLease producerLease = default;
            var handedOff = false;
            try
            {
                var registration = PrepareGeneratedServerStream(
                    dispatcher, PendingCallKind.DuplexStreaming, method, control, cancellationToken);
                connection = registration.Connection;
                requestId = registration.RequestId;
                admission = connection.PendingCalls.RetainNStudyProducer(requestId);
                if (admission is null)
                    return Task.CompletedTask;
                producerLease = control.InputLifetime?.TakeLease() ?? default;
                var emission = SendRpcCall(
                    connection.Session,
                    control.SiteForDispatch.RequireRoute(connection),
                    method.MethodId,
                    requestId,
                    ProtocolV2FrameFlags.Cancellable,
                    request,
                    requestCodec,
                    control.Deadline,
                    control.Metadata,
                    observeEmission: control.Deadline.HasValue,
                    // The pending entry must release a stalled head when this call ends.
                    cancellationToken: admission.Token,
                    publicationTable: connection.PendingCalls,
                    useInputHeadReceipt: true);
                // Only the producer's live owners cross the asynchronous boundary.
                var pump = RunDuplexProducerAsync(dispatcher, registrationLease, connection, requestId,
                    admission, producerLease, streams, emission);
                handedOff = true;
                return pump;
            }
            catch (Exception exception)
            {
                CompleteFailedGeneratedStream(dispatcher, connection, requestId, exception);
                return Task.CompletedTask;
            }
            finally
            {
                if (!handedOff)
                    ReleaseDuplexProducer(dispatcher, registrationLease, connection, admission, producerLease);
            }
        }
        catch (Exception exception)
        {
            // Keep retention and cleanup faults on the supervised Task.
            return CaptureDuplexStartupFailureAsync(exception);
        }
    }

    private async Task RunDuplexProducerAsync<TResponse, TStreams>(
        PooledAsyncStreamDispatcher<TResponse> dispatcher,
        long registrationLease,
        ClientConnection connection,
        long requestId,
        PendingInputProducer admission,
        SharpLinkDynamicModuleLease producerLease,
        TStreams streams,
        ValueTask emission)
        where TStreams : struct, IRpcClientStreamWriter
    {
        try
        {
            await emission.ConfigureAwait(false);
            // A duplex handler may respond before reading any input. Keep that
            // output observable even when the producer has a synchronous prefix.
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            if (connection.PendingCalls.TryStartNStudyProducer(requestId, admission))
                await streams.WriteAsync(connection, requestId, admission.Token).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            CompleteFailedGeneratedStream(dispatcher, connection, requestId, exception);
        }
        finally
        {
            ReleaseDuplexProducer(dispatcher, registrationLease, connection, admission, producerLease);
        }
    }

    private static void ReleaseDuplexProducer<TResponse>(
        PooledAsyncStreamDispatcher<TResponse> dispatcher,
        long registrationLease,
        ClientConnection? connection,
        PendingInputProducer? admission,
        SharpLinkDynamicModuleLease producerLease)
    {
        try { producerLease.Dispose(); }
        finally
        {
            try
            {
                if (admission is not null)
                    connection!.PendingCalls.ReleaseNStudyProducer(admission);
            }
            finally { dispatcher.ReleaseRegistrationRetention(registrationLease); }
        }
    }

    private static async Task CaptureDuplexStartupFailureAsync(Exception exception)
    {
        await Task.CompletedTask.ConfigureAwait(false);
        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(exception);
    }

    private StreamCallRegistration PrepareGeneratedServerStream<TResponse>(
        PooledAsyncStreamDispatcher<TResponse> dispatcher,
        PendingCallKind kind,
        RpcMethodDescriptor method,
        ResolvedCallControl control,
        CancellationToken cancellationToken,
        bool captureTerminalSignal = false)
    {
        var outcome = _endpointAdmissionPolicy is null ? null : new AttemptOutcomeState(this, method);
        if (outcome is null)
            SharpLinkTelemetry.RecordClientAttempt();
        PendingCallTerminalSignal? terminalSignal = null;
        ClientConnection? connection = null;
        var reservationOwned = false;
        var requestId = 0L;
        try
        {
            EnsureLogicalCallProgress(control);
            connection = GetReadyConnection(method, retrySelection: default, outcome, control.SiteForDispatch);
            reservationOwned = true;
            EnsureLogicalCallProgress(control);

            // The pump can report a plain head's transport failure to the pending table
            // without a successful-flush waiter. Keep the terminal signal for negotiated
            // compression (the provider observes it), admission, and dynamic output owners.
            if (captureTerminalSignal && (connection.Session.CompressionProfile is not null ||
                                          outcome is not null ||
                                          control.OutputLifetime is not null))
                terminalSignal = new PendingCallTerminalSignal(outcome);

            IPendingCallCompletionObserver? completionObserver = terminalSignal;
            completionObserver ??= outcome;
            requestId = connection.PendingCalls.RegisterStream(
                kind,
                dispatcher,
                control.Deadline,
                cancellationToken,
                completionObserver);
            reservationOwned = false;
            if (!connection.PendingCalls.Contains(requestId))
            {
                cancellationToken.ThrowIfCancellationRequested();
                _ = control.LogicalCall?.TryClaimDeadline();
                throw CreateDeadlineExceededException();
            }
            dispatcher.SetConsumerAbandonedCallback(connection.ConsumerAbandonedCallback, requestId);
            connection.Session.StreamManager.Register(requestId, 0, dispatcher);
            return new StreamCallRegistration(connection, requestId, terminalSignal);
        }
        catch (Exception exception)
        {
            if (reservationOwned)
                connection!.ReleaseCallAdmissionReservation();
            exception = ArbitrateLogicalCallFailure(control, exception);
            if (connection is not null && requestId != 0)
            {
                connection.PendingCalls.TryComplete(
                    requestId,
                    exception is SharpLinkException { Code: SharpLinkErrorCode.DeadlineExceeded }
                        ? PendingCallCompletionReason.DeadlineExceeded
                        : PendingCallCompletionReason.SendFailure,
                    exception is SharpLinkException { Code: SharpLinkErrorCode.DeadlineExceeded } ? null : exception);
            }
            else
            {
                outcome?.CompleteLocalFailure(exception);
            }
            terminalSignal?.StopObservingTerminal();
            throw exception;
        }
    }

    private void CompleteFailedGeneratedStream<TResponse>(
        PooledAsyncStreamDispatcher<TResponse> dispatcher,
        ClientConnection? connection,
        long requestId,
        Exception exception)
    {
        if (connection is not null && requestId != 0)
            connection.PendingCalls.TryComplete(requestId, PendingCallCompletionReason.SendFailure, exception);
        else
            dispatcher.Complete(exception);
    }

    private readonly record struct StreamCallRegistration(
        ClientConnection Connection,
        long RequestId,
        PendingCallTerminalSignal? TerminalSignal);
}
