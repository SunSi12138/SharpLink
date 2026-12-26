using System.Runtime.CompilerServices;

namespace SharpLink.Server;

internal sealed partial class SharpLinkServer
{
    private ValueTask DispatchOneWayRpc(
        ServerConnectionState connection,
        long requestId,
        ProtocolV2FrameFlags flags,
        ReadOnlySequence<byte> payload,
        StripedLongMap<ServerCallCancellationState> requestCancellationMap,
        CancellationToken serverLoopToken,
        AdmissionProgram? admissionProgram,
        ServerRequestEnvelope request,
        in DispatchPreparation preparation,
        ServerPreparedBindings.Use binding,
        int declaredClientStreamCount,
        ServerCallCancellationState? admittedCallState = null,
        bool admissionGranted = false,
        int admittedClientStreamCount = 0,
        ServerRetainedAdmissionPayload? retainedAdmissionPayload = null)
    {
        var ownsAdmissionProgramUse = admissionProgram is not null && !admissionGranted;
        try
        {
            var session = connection.Session;
            var isCancellable = (flags & ProtocolV2FrameFlags.Cancellable) != 0;
            var isCompressed = (flags & ProtocolV2FrameFlags.Compressed) != 0;
            if (!preparation.IsBound)
            {
                if (admittedCallState is not null)
                {
                    DrainRejectedOneWayStreams(session, requestId, admittedClientStreamCount);
                    ReleaseAdmissionCallState(requestCancellationMap, requestId, admittedCallState);
                    return ValueTask.CompletedTask;
                }
                if (declaredClientStreamCount != 0)
                {
                    // Counted input can be drained without the retiring registry.
                    DrainRejectedOneWayStreams(session, requestId, declaredClientStreamCount);
                    return ValueTask.CompletedTask;
                }
                if (connection.PreparedBindings.IsRetired(request.InterfaceHash))
                    return ValueTask.CompletedTask;
                return TerminateUnresolvableOneWayRequest(session, requestId);
            }

            // Only the exact method's shape can reach a typed route. The independent
            // count is enough to discard input even if the exact method isn't available.
            var facts = preparation.Facts;
            if (!preparation.HasMethod ||
                facts.Descriptor.Kind != RpcMethodKind.OneWay ||
                facts.Descriptor.HasClientStreams != (declaredClientStreamCount != 0) ||
                facts.Descriptor.ClientStreamCount != declaredClientStreamCount)
            {
                if (admittedCallState is not null)
                {
                    DrainRejectedOneWayStreams(session, requestId, admittedClientStreamCount);
                    ReleaseAdmissionCallState(requestCancellationMap, requestId, admittedCallState);
                    return ValueTask.CompletedTask;
                }
                if (declaredClientStreamCount != 0)
                {
                    DrainRejectedOneWayStreams(session, requestId, declaredClientStreamCount);
                    return ValueTask.CompletedTask;
                }
                return TerminateUnresolvableOneWayRequest(session, requestId);
            }
            var descriptor = facts.Descriptor;
            if (IsDeadlineExceeded(request.RpcDeadline))
            {
                DrainRejectedOneWayStreams(
                    session,
                    requestId,
                    admittedCallState is null
                        ? descriptor.ClientStreamCount
                        : admittedClientStreamCount);
                if (admittedCallState is not null)
                    ReleaseAdmissionCallState(requestCancellationMap, requestId, admittedCallState);
                return ValueTask.CompletedTask;
            }
            if (!preparation.AcceptsCalls)
            {
                DrainRejectedOneWayStreams(
                    session,
                    requestId,
                    admittedCallState is null
                        ? descriptor.ClientStreamCount
                        : admittedClientStreamCount);
                if (admittedCallState is not null)
                    ReleaseAdmissionCallState(requestCancellationMap, requestId, admittedCallState);
                return ValueTask.CompletedTask;
            }

            var moduleCancellation = preparation.ModuleCancellation;
            if (admissionProgram is not null && !admissionGranted)
            {
                admittedCallState = CreateAdmissionWaitState(
                    connection,
                    requestId,
                    request.RpcDeadline,
                    serverLoopToken,
                    moduleCancellation,
                    requestCancellationMap);
                admittedCallState.AttachAdmissionProgramUse(admissionProgram);
                ownsAdmissionProgramUse = false;
                var admissionController = admissionProgram.Controller;
                ValueTask<AdmissionDecision> admissionTask;
                try
                {
                    admissionTask = admissionController.AcquireAsync(
                        CreateAdmissionContext(connection, descriptor, request),
                        checked((int)payload.Length),
                        admissionProgram.QueueOneWayCalls,
                        request.RpcDeadline,
                        cancellationToken: default,
                        deferredInvocation: admittedCallState);
                }
                catch (Exception exception)
                {
                    LogOnewayRpcDispatchFailed(_logger, exception);
                    DrainRejectedOneWayStreams(session, requestId, descriptor.ClientStreamCount);
                    _ = RejectAdmission(
                        session,
                        requestId,
                        AdmissionDecision.Reject(
                            "partition_selector", "partition", SharpLinkErrorCode.Internal),
                        oneWay: true);
                    ReleaseAdmissionCallState(
                        requestCancellationMap, requestId, admittedCallState);
                    return ValueTask.CompletedTask;
                }
                if (!admissionTask.IsCompletedSuccessfully)
                {
                    var canUsePlainOwner = !isCompressed && descriptor.ClientStreamCount == 0 &&
                        !admissionTask.IsCompleted;
                    if (!TryCopyQueuedAdmissionPayload(payload, flags, canUsePlainOwner,
                            canUsePlainOwner ? GetSmallQueuedMetadata(in request, payload.Length) : null,
                            out var retainedPayload))
                    {
                        admittedCallState.TryCancel(ServerCallCancellationReason.AdmissionResourceExhausted);
                        return RejectQueuedAdmissionForRetainedBudgetAsync(
                            admissionTask,
                            connection,
                            requestId,
                            requestCancellationMap,
                            admittedCallState,
                            oneWay: true,
                            descriptor.ClientStreamCount);
                    }

                    if (TryReserveQueuedAdmissionRequestStreams(
                            connection, requestId, descriptor.ClientStreamCount, admittedCallState,
                            retainedPayload, retainUntilLocalCompletion: true) is { } reservationFailure)
                    {
                        return FinishRejectedQueuedAdmissionAsync(admissionTask, connection, requestId,
                            requestCancellationMap, admittedCallState, oneWay: true, reservationFailure);
                    }
                    return AwaitOneWayAdmissionAsync(
                        admissionTask,
                        retainedPayload,
                        connection,
                        requestId,
                        flags,
                        requestCancellationMap,
                        serverLoopToken,
                        facts,
                        admittedCallState,
                        admissionProgram,
                        binding,
                        moduleCancellation);
                }

                var decision = admissionTask.Result;
                if (!decision.IsAcquired)
                {
                    DrainRejectedOneWayStreams(session, requestId, descriptor.ClientStreamCount);
                    _ = RejectAdmission(connection.Session, requestId, decision, oneWay: true);
                    ReleaseAdmissionCallState(requestCancellationMap, requestId, admittedCallState);
                    return ValueTask.CompletedTask;
                }
                admittedCallState.AttachAdmissionLease(decision.Lease!);
                admittedCallState.BeginDeferredAdmissionCancellation();
            }

            if (!binding.CanPrepareDispatch())
            {
                DrainRejectedOneWayStreams(session, requestId, descriptor.ClientStreamCount);
                if (admittedCallState is not null)
                    ReleaseAdmissionCallState(requestCancellationMap, requestId, admittedCallState);
                return ValueTask.CompletedTask;
            }

            // Share the existing Unary slots only on direct, plain OneWay dispatch.
            // A busy cache still falls back to a normal, capacity-counted heap permit.
            var reusePlainPermit = admissionProgram is null && admittedCallState is null &&
                !isCompressed && !isCancellable && !request.RpcDeadline.HasValue &&
                !moduleCancellation.CanBeCanceled && descriptor.ClientStreamCount == 0;
            var admission = _callAdmission.TryReserveDispatchCall(
                connection, mayDecode: isCompressed, reusePlainPermit, out var requestOwner);
            if (admission != ServerCallAdmissionResult.Acquired)
            {
                DrainRejectedOneWayStreams(session, requestId, descriptor.ClientStreamCount);
                if (admittedCallState is not null)
                    ReleaseAdmissionCallState(requestCancellationMap, requestId, admittedCallState);
                Interlocked.Increment(ref _rejectedOneWayCalls);
                if (admission is ServerCallAdmissionResult.PerConnectionCapacityExhausted or
                    ServerCallAdmissionResult.ServerCapacityExhausted)
                {
                    var reason = GetCallCapacityExhaustionReason(admission);
                    SharpLinkTelemetry.RecordResourceExhausted("server", reason);
                    LogOnewayRpcResourceExhausted(_logger, reason);
                }
                return ValueTask.CompletedTask;
            }

            IRpcByteBufferWriter? decodedRequestOwner = null;
            try
            {
                if (isCompressed)
                {
                    admittedCallState = EnsurePreDecodeCallState(
                        connection,
                        admittedCallState,
                        requestId,
                        request.RpcDeadline,
                        serverLoopToken,
                        moduleCancellation,
                        requestCancellationMap);
                    if (!TryPrepareCompressedRequestDecode(
                            requestOwner,
                            retainedAdmissionPayload?.RetainedPermit,
                            flags,
                            payload,
                            out var decodePermit,
                            out var resourceRejection))
                    {
                        retainedAdmissionPayload?.Dispose();
                        requestOwner.ReleaseDecodeResources();
                        var rejection = resourceRejection ?? throw new InvalidOperationException(
                            "Compressed one-way decode resource rejection is missing its error.");
                        var reason = SharpLinkResourceExhaustion.GetReason(rejection);
                        Interlocked.Increment(ref _rejectedOneWayCalls);
                        LogOnewayRpcResourceExhausted(_logger, reason);
                        DrainFailedOneWayStreams(session, requestId, descriptor.ClientStreamCount);
                        ReleaseOneWayDispatchResources(
                            admittedCallState,
                            requestId,
                            requestCancellationMap,
                            connection,
                            requestOwner);
                        return ValueTask.CompletedTask;
                    }

                    if ((flags & ProtocolV2FrameFlags.HasMetadata) == 0)
                    {
                        // Preserve the original no-metadata decode/release/parse path.
                        // Do not snapshot the encoded sequence or compare its prefix.
                        payload = session.DecodeInboundPayload(
                            ProtocolV2FrameType.Request,
                            flags,
                            payload,
                            admittedCallState.InvocationToken,
                            out decodedRequestOwner);
                        retainedAdmissionPayload?.Dispose();
                        decodePermit!.CompleteDecode();
                        request = ReadRequestEnvelope(
                            session, payload, flags, request.RpcDeadline);
                    }
                    else
                    {
                        var encodedPayload = payload;
                        payload = session.DecodeInboundPayload(
                            ProtocolV2FrameType.Request,
                            flags,
                            payload,
                            admittedCallState.InvocationToken,
                            out decodedRequestOwner);
                        // Only metadata reuse needs both owners alive while comparing.
                        request = ServerRequestEnvelopeReader.ReadDecoded(
                            session, payload, encodedPayload, in request, flags,
                            _protocolOptions.MaxMetadataBytes, _runtimeContext.TimeProvider);
                        retainedAdmissionPayload?.Dispose();
                        decodePermit!.CompleteDecode();
                    }
                }
            }
            catch (SharpLinkException exception) when (
                exception.Code is SharpLinkErrorCode.DataLoss or SharpLinkErrorCode.Internal)
            {
                retainedAdmissionPayload?.Dispose();
                session.ReturnDecodedPayload(decodedRequestOwner);
                decodedRequestOwner = null;
                requestOwner.ReleaseDecodeResources();
                Interlocked.Increment(ref _rejectedOneWayCalls);
                LogOnewayRpcDispatchFailed(_logger, exception);
                DrainFailedOneWayStreams(session, requestId, descriptor.ClientStreamCount);
                ReleaseOneWayDispatchResources(
                    admittedCallState,
                    requestId,
                    requestCancellationMap,
                    connection,
                    requestOwner);
                return ValueTask.CompletedTask;
            }
            catch (OperationCanceledException)
            {
                retainedAdmissionPayload?.Dispose();
                session.ReturnDecodedPayload(decodedRequestOwner);
                decodedRequestOwner = null;
                requestOwner.ReleaseDecodeResources();
                DrainFailedOneWayStreams(session, requestId, descriptor.ClientStreamCount);
                ReleaseOneWayDispatchResources(
                    admittedCallState,
                    requestId,
                    requestCancellationMap,
                    connection,
                    requestOwner);
                return ValueTask.CompletedTask;
            }
            catch
            {
                retainedAdmissionPayload?.Dispose();
                session.ReturnDecodedPayload(decodedRequestOwner);
                decodedRequestOwner = null;
                requestOwner.ReleaseDecodeResources();
                DrainFailedOneWayStreams(session, requestId, descriptor.ClientStreamCount);
                ReleaseOneWayDispatchResources(
                    admittedCallState,
                    requestId,
                    requestCancellationMap,
                    connection,
                    requestOwner);
                throw;
            }

            if (IsDeadlineExceeded(request.RpcDeadline) || serverLoopToken.IsCancellationRequested)
            {
                session.ReturnDecodedPayload(decodedRequestOwner);
                decodedRequestOwner = null;
                requestOwner.ReleaseDecodeResources();
                DrainFailedOneWayStreams(session, requestId, descriptor.ClientStreamCount);
                ReleaseOneWayDispatchResources(
                    admittedCallState,
                    requestId,
                    requestCancellationMap,
                    connection,
                    requestOwner);
                return ValueTask.CompletedTask;
            }

            if (admittedCallState is not null)
            {
                if (!admittedCallState.TryActivateRequest(requestOwner))
                {
                    session.ReturnDecodedPayload(decodedRequestOwner);
                    decodedRequestOwner = null;
                    requestOwner.ReleaseDecodeResources();
                    DrainFailedOneWayStreams(session, requestId, descriptor.ClientStreamCount);
                    ReleaseOneWayDispatchResources(
                        admittedCallState,
                        requestId,
                        requestCancellationMap,
                        connection,
                        requestOwner);
                    return ValueTask.CompletedTask;
                }
            }
            else
            {
                requestOwner.Activate();
            }

            var supportsCooperativeCancellation =
                (isCancellable || moduleCancellation.CanBeCanceled) &&
                facts.Descriptor.SupportsCancellation;
            var callState = admittedCallState ?? CreateTrackedCallState(
                connection,
                requestId,
                request.RpcDeadline,
                serverLoopToken,
                moduleCancellation,
                supportsCooperativeCancellation,
                requestCancellationMap);
            if (decodedRequestOwner is not null)
            {
                callState = EnsureTrackedCallState(
                    connection, callState, requestId, request.RpcDeadline,
                    serverLoopToken, moduleCancellation, requestCancellationMap);
                callState.AttachPayloadOwner(_runtimeContext.Buffers, decodedRequestOwner);
                decodedRequestOwner = null;
            }
            var invokeToken = supportsCooperativeCancellation
                ? callState!.InvocationToken
                : serverLoopToken;

            var callContext = CreateCallContext(
                connection, descriptor, requestId,
                request.RpcDeadline, request.Metadata, invokeToken);
            try
            {
                // #299 deliberately excludes OneWay from generic pre-invocation reservation. Install
                // the same promoted route here, before interceptors can short-circuit, and retain it
                // until local OneWay completion so typed-input abandonment has a stable owner.
                if (descriptor.ClientStreamCount != 0)
                {
                    // An immediate, non-cancellable call may not have a tracked state
                    // yet. Establish its exact owner before the mailbox becomes visible.
                    callState = EnsureTrackedCallState(
                        connection, callState, requestId, request.RpcDeadline,
                        serverLoopToken, moduleCancellation, requestCancellationMap);
                    ReservePreInvocationRequestStreams(
                        connection, descriptor.ClientStreamCount, requestId, invokeToken,
                        callState.CaptureLease(requestId).TerminalOwner);
                }

                var invokeTask = InvokeServiceAsync(
                    connection,
                    session,
                    facts,
                    binding,
                    callState,
                    requestId,
                    request.Arguments,
                    output: null,
                    invokeToken,
                    callContext);
                if (TryConsumeCompletedDispatch(invokeTask))
                {
                    if (callContext is SharpLinkServerInvocationContext
                        {
                            Status: SharpLinkInvocationStatus.Pending
                        } interceptorContext)
                        interceptorContext.Status = SharpLinkInvocationStatus.Succeeded;
                    DrainCompletedOneWayStreams(session, requestId, descriptor.ClientStreamCount);
                    TryClaimCallCompletion(callState, request.RpcDeadline, serverLoopToken);
                    ReleaseOneWayDispatchResources(
                        callState,
                        requestId,
                        requestCancellationMap,
                        connection,
                        requestOwner);
                    return ValueTask.CompletedTask;
                }

                callState = EnsureTrackedCallState(
                    connection, callState, requestId, request.RpcDeadline,
                    serverLoopToken, moduleCancellation, requestCancellationMap);
                return AwaitOneWayDispatchAsync(
                    invokeTask,
                    callState,
                    requestId,
                    requestCancellationMap,
                    connection,
                    callContext,
                    session,
                    descriptor,
                    invokeToken,
                    requestOwner);
            }
            catch (Exception ex)
            {
                DrainFailedOneWayStreams(session, requestId, descriptor.ClientStreamCount);
                if (TryClaimCallCompletion(callState, request.RpcDeadline, serverLoopToken))
                {
                    LogOnewayRpcDispatchFailed(_logger, MapServiceException(
                        ex, callContext, session, descriptor, requestId, invokeToken));
                }
                ReleaseOneWayDispatchResources(
                    callState,
                    requestId,
                    requestCancellationMap,
                    connection,
                    requestOwner);
                return ValueTask.CompletedTask;
            }
        }
        finally
        {
            if (ownsAdmissionProgramUse)
                admissionProgram!.ReleaseUse();
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask RejectQueuedAdmissionForRetainedBudgetAsync(
        ValueTask<AdmissionDecision> admissionTask,
        ServerConnectionState connection,
        long requestId,
        StripedLongMap<ServerCallCancellationState> requestCancellationMap,
        ServerCallCancellationState callState,
        bool oneWay,
        int clientStreamCount = 0)
    {
        var rejection = CreateRetainedCompressedResourceExhaustion();
        try
        {
            if (oneWay)
            {
                Interlocked.Increment(ref _rejectedOneWayCalls);
                DrainRejectedOneWayStreams(connection.Session, requestId, clientStreamCount);
                LogOnewayRpcResourceExhausted(
                    _logger,
                    SharpLinkResourceExhaustion.ServerRetainedCompressedBytes);
            }
            else
            {
                await connection.Session.SendRpcErrorWithBackpressureAsync(
                    requestId,
                    rejection,
                    connection.ConnectionToken).ConfigureAwait(false);
            }
        }
        finally
        {
            await FinishRejectedQueuedAdmissionAsync(admissionTask, connection, requestId,
                requestCancellationMap, callState, oneWay).ConfigureAwait(false);
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    internal static async ValueTask FinishRejectedQueuedAdmissionAsync(
        ValueTask<AdmissionDecision> admissionTask,
        ServerConnectionState connection,
        long requestId,
        StripedLongMap<ServerCallCancellationState> requestCancellationMap,
        ServerCallCancellationState callState,
        bool oneWay,
        Exception? reservationFailure = null)
    {
        try
        {
            AdmissionDecision decision;
            try { decision = await admissionTask.ConfigureAwait(false); }
            catch (OperationCanceledException) { decision = default; }
            if (decision.HasBoundLogicalPermit)
                callState.ReleaseBoundLogicalAdmission();
            else
                decision.Lease?.Dispose();
        }
        catch (OperationCanceledException) when (reservationFailure is null)
        {
            // Retained-budget rejection already owns the terminal response.
        }
        catch (Exception exception) when (reservationFailure is not null)
        {
            reservationFailure = CombineTerminalExceptions(reservationFailure, exception);
        }
        finally
        {
            if (reservationFailure is not null)
            {
                // Multi-input registration may have installed a prefix of the routes.
                try { CompleteFailedRequestStreams(connection.Session, requestId, reservationFailure); }
                catch (Exception exception) { reservationFailure = CombineTerminalExceptions(reservationFailure, exception); }
                try { ReleaseAdmissionCallState(requestCancellationMap, requestId, callState); }
                catch (Exception exception) { reservationFailure = CombineTerminalExceptions(reservationFailure, exception); }
            }
            else if (oneWay)
                ReleaseAdmissionCallState(requestCancellationMap, requestId, callState);
            else
                ReleasePendingAdmissionState(connection.Session, requestCancellationMap, requestId, callState);
        }

        // Route exhaustion already faulted this peer. Surface other registration
        // failures to the dispatch observer only after releasing all ownership.
        if (reservationFailure is not null and not SharpLinkException { Code: SharpLinkErrorCode.ResourceExhausted })
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(reservationFailure);
    }

    private ServerCallCancellationState CreateAdmissionWaitState(
        ServerConnectionState connection,
        long requestId,
        RpcDeadline deadline,
        CancellationToken serverLoopToken,
        CancellationToken moduleDrainingToken,
        StripedLongMap<ServerCallCancellationState> requestCancellationMap)
    {
        var callState = ServerCallCancellationState.Rent(
            requestId,
            deadline,
            _runtimeContext.TimeProvider,
            serverLoopToken,
            _forceStopCts.Token,
            moduleDrainingToken,
            supportsCooperativeCancellation: false);
        requestCancellationMap.Set(requestId, callState);
        connection.DeadlineScheduler.Register(callState);
        return callState;
    }

    private static AdmissionRequestContext CreateAdmissionContext(
        ServerConnectionState connection,
        RpcMethodDescriptor descriptor,
        ServerRequestEnvelope request)
        => new(
            descriptor.ContractId,
            descriptor.MethodId,
            descriptor.Kind,
            connection.Session.Id,
            connection.AuthenticationContext,
            request.Metadata);

    private static ValueTask TerminateUnresolvableOneWayRequest(
        RpcSession session,
        long requestId)
    {
        session.NotifyDisconnected(new SharpLinkException(
            SharpLinkErrorCode.ConnectionClosed,
            $"OneWay request {requestId} could not resolve its service or method registration; closing the connection because its client-stream shape is unknown."));
        return ValueTask.CompletedTask;
    }

    private ValueTask RejectAdmission(
        RpcSession session,
        long requestId,
        AdmissionDecision decision,
        bool oneWay,
        ServerCallCancellationState? callState = null,
        CancellationToken cancellationToken = default)
    {
        if (!oneWay && callState is not null && !callState.TryClaimResponse())
        {
            return session.SendRpcErrorWithBackpressureAsync(
                requestId,
                MapServerCancellationException(callState, callState.Deadline),
                cancellationToken);
        }

        var scope = decision.Scope ?? "server";
        var reason = decision.Reason ?? "unknown";
        var resourceExhaustionReason = GetAdmissionResourceExhaustionReason(reason);
        SharpLinkTelemetry.RecordAdmissionRejected(scope, reason);
        if (decision.ErrorCode == SharpLinkErrorCode.ResourceExhausted)
            SharpLinkTelemetry.RecordResourceExhausted(
                "server",
                resourceExhaustionReason);
        if (oneWay)
        {
            Interlocked.Increment(ref _rejectedOneWayCalls);
            SharpLinkTelemetry.RecordAdmissionOneWayDropped(scope, reason);
            if (ShouldLogOneWayAdmissionRejection())
                LogOnewayRpcResourceExhausted(
                    _logger,
                    resourceExhaustionReason);
            return ValueTask.CompletedTask;
        }

        if (decision.ErrorCode == SharpLinkErrorCode.ResourceExhausted)
        {
            return session.SendRpcErrorWithBackpressureAsync(
                requestId,
                decision.ErrorCode,
                SharpLinkResourceExhaustion.GetDetailCode(resourceExhaustionReason),
                GetAdmissionRejectionMessage(resourceExhaustionReason, scope, reason),
                cancellationToken);
        }

        return session.SendRpcErrorWithBackpressureAsync(
            requestId,
            new SharpLinkException(decision.ErrorCode, "Server stopped accepting new calls."),
            cancellationToken);
    }

    // The two queue-budget failures have a fixed wire message. Keep the
    // general formatter for limiter-specific scopes and future reasons.
    internal static string GetAdmissionRejectionMessage(string resourceExhaustionReason, string scope, string reason)
        => (resourceExhaustionReason, scope, reason) switch
        {
            (SharpLinkResourceExhaustion.AdmissionQueue, "queue", "queue_count") =>
                $"Server admission rejected the call ({SharpLinkResourceExhaustion.AdmissionQueue}; queue/queue_count).",
            (SharpLinkResourceExhaustion.AdmissionQueue, "queue", "queue_bytes") =>
                $"Server admission rejected the call ({SharpLinkResourceExhaustion.AdmissionQueue}; queue/queue_bytes).",
            _ => $"Server admission rejected the call ({resourceExhaustionReason}; {scope}/{reason})."
        };

    private ValueTask PublishAdmissionError(
        RpcSession session,
        long requestId,
        ServerCallCancellationState callState,
        SharpLinkException admissionError,
        CancellationToken cancellationToken)
    {
        var terminalError = callState.TryClaimResponse()
            ? admissionError
            : MapServerCancellationException(callState, callState.Deadline);
        return session.SendRpcErrorWithBackpressureAsync(
            requestId,
            terminalError,
            cancellationToken);
    }

    private bool ShouldLogOneWayAdmissionRejection()
        => _oneWayAdmissionLogThrottle.ShouldLog(
            _runtimeContext.TimeProvider.GetTimestamp(),
            out _);

    private static string GetAdmissionResourceExhaustionReason(string reason)
        => reason switch
        {
            "concurrency" => SharpLinkResourceExhaustion.AdmissionConcurrency,
            "queue_count" or "queue_bytes" => SharpLinkResourceExhaustion.AdmissionQueue,
            "pre_admission_stream_bytes" => SharpLinkResourceExhaustion.ServerPreAdmissionStreamBytes,
            "rate" => SharpLinkResourceExhaustion.AdmissionRate,
            "partition_capacity" => SharpLinkResourceExhaustion.AdmissionPartitionCapacity,
            _ => SharpLinkResourceExhaustion.AdmissionOther
        };

    private static AdmissionDecision CreateAdmissionCancellationDecision(
        ServerCallCancellationState callState)
        => callState.Reason switch
        {
            ServerCallCancellationReason.DeadlineExceeded => AdmissionDecision.Reject(
                "deadline", SharpLinkErrorCode.DeadlineExceeded),
            ServerCallCancellationReason.ConnectionClosed => AdmissionDecision.Reject(
                "disconnect", SharpLinkErrorCode.ConnectionClosed),
            ServerCallCancellationReason.AdmissionResourceExhausted => AdmissionDecision.Reject(
                "queue_bytes", SharpLinkErrorCode.ResourceExhausted),
            ServerCallCancellationReason.PreAdmissionStreamResourceExhausted => AdmissionDecision.Reject(
                "pre_admission_stream_bytes", SharpLinkErrorCode.ResourceExhausted),
            ServerCallCancellationReason.ServerStopping or ServerCallCancellationReason.ModuleDraining =>
                AdmissionDecision.Reject("draining", SharpLinkErrorCode.Unavailable),
            _ => AdmissionDecision.Reject("cancelled", SharpLinkErrorCode.Cancelled)
        };

    private static void ReleasePendingAdmissionState(
        RpcSession session,
        StripedLongMap<ServerCallCancellationState> requestCancellationMap,
        long requestId,
        ServerCallCancellationState callState)
    {
        session.StreamManager.CompleteRequestStreams(
            requestId,
            SharpLinkErrorCode.ResourceExhausted,
            "Call ended before stream admission completed.");
        ReleaseAdmissionCallState(requestCancellationMap, requestId, callState);
    }

    private static void ReleaseAdmissionCallState(
        StripedLongMap<ServerCallCancellationState> requestCancellationMap,
        long requestId,
        ServerCallCancellationState callState)
    {
        requestCancellationMap.TryRemove(requestId, callState);
        callState.Dispose();
    }

    private void ReleaseOneWayDispatchResources(
        ServerCallCancellationState? callState,
        long requestId,
        StripedLongMap<ServerCallCancellationState> requestCancellationMap,
        ServerConnectionState connection,
        ServerDispatchPermit requestPermit)
    {
        _ = connection;
        if (callState is not null)
        {
            requestPermit.TransferDecodedBytesTo(callState);
            requestCancellationMap.TryRemove(requestId, callState);
            callState.Dispose();
        }
        requestPermit.Dispose();
    }

}
