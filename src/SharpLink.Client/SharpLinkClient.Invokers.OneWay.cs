namespace SharpLink.Client;

internal sealed partial class SharpLinkClient
{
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

    private ValueTask InvokeOneWayTransportAsync<TRequest, TStreams>(
        RpcMethodDescriptor method,
        TRequest request,
        IRpcCodec<TRequest> requestCodec,
        TStreams streams,
        ResolvedCallControl control,
        CancellationToken cancellationToken)
        where TStreams : struct, IRpcClientStreamWriter
    {
        if (control.SiteForDispatch.AutoBind is not null)
            return BindAndInvokeOneWayAsync(method, request, requestCodec, streams, control, cancellationToken);
        return method.HasClientStreams
            ? InvokeOneWayStreamingCoreAsync(method, request, requestCodec, streams, control, cancellationToken)
            : InvokeOneWayPlainCoreAsync(method, request, requestCodec, control, cancellationToken);
    }

    private async ValueTask InvokeOneWayPlainCoreAsync<TRequest>(
        RpcMethodDescriptor method,
        TRequest request,
        IRpcCodec<TRequest> requestCodec,
        ResolvedCallControl control,
        CancellationToken cancellationToken,
        bool releaseLogicalInvocation = false)
    {
        using var logical = new DirectLogicalInvocationRelease(releaseLogicalInvocation ? this : null);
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
                    var binding = control.SiteForDispatch.RequireRoute(connection, method.MethodId, control.Metadata);
                    emission = CanSendSmallOneWay(requestCodec, control.OneWayPath, timed, control.Metadata)
                        ? SendSmallOneWay(connection.Session, binding, method.MethodId, control.LocalMethodSlot, requestId, request, requestCodec)
                        : SendRpcCall(connection.Session, binding, method.MethodId, control.LocalMethodSlot, requestId, flags, request,
                            requestCodec, control.Deadline, control.Metadata, observeEmission: timed, directCompletion: waiter);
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

    [AsyncMethodBuilder(typeof(CollectibleAwarePoolingAsyncValueTaskMethodBuilder))]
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
        var supervised = false;
        try
        {
            admission = table.RetainInputProducer(requestId);
            if (admission is not null)
            {
                if (admission.Peer)
                {
                    BeginFrameworkOperation(admission, "OneWayStreamingProducer");
                    supervised = true;
                }
                var streamCancellationToken = admission.ProducerToken;
                // The pending call owns producer cancellation and request publication.
                var emission = SendRpcCall(
                    connection.Session,
                    control.SiteForDispatch.RequireRoute(connection, method.MethodId, control.Metadata),
                    method.MethodId, control.LocalMethodSlot,
                    requestId,
                    flags,
                    request,
                    requestCodec,
                    control.Deadline,
                    control.Metadata,
                    observeEmission: control.Deadline.HasValue,
                    cancellationToken: streamCancellationToken,
                    publicationTable: table,
                    oneWayInputCount: method.ClientStreamCount);
                await emission.ConfigureAwait(false);
                // No receipt is involved: the exact local head append is sufficient.
                // Non-intercepted module calls also have a null InputLifetime. Only the
                // static single-input route opts in, once, after the head is published.
                var pooledInputs = control.OneWayPath == StaticOneWayPath.SingleInput && !typeof(TStreams).IsCollectible
                    ? GetPooledSizedCreditInputCount(connection, method, in control)
                    : 0;
                if (table.TryStartInputProducer(requestId, admission, pooledInputs))
                {
                    admission.HasOneWaySiblings = method.ClientStreamCount > 1;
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
                    if (admission.WaitForOneWayNotification() is { } notification)
                        await notification.ConfigureAwait(false);
                    if (!sentEof && admission.RequestPublished)
                        CompleteOneWayInputProducer(connection.Session, requestId, method.ClientStreamCount);
                }
                finally
                {
                    try { table.ReleaseInputProducer(admission); }
                    finally
                    {
                        if (supervised)
                            CompleteFrameworkOperation(admission);
                    }
                }
            }
        }

        // Registration may already have completed and removed the pending entry. Its operation
        // still owns that terminal result and must be consumed exactly once to return it to the pool.
        _ = await oneWayStreamLease.Operation.AsValueTask().ConfigureAwait(false);
    }

    private void CompleteOneWayInputProducer(RpcSession session, long requestId, int count)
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
}
