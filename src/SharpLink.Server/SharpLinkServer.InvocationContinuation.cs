namespace SharpLink.Server;

internal sealed partial class SharpLinkServer
{
    /// <summary>
    /// Continues two-way dispatch without resolving the service before the execution gate.
    /// </summary>
    private ValueTask ContinueRpcDispatch(
        ServerConnectionState connection,
        long requestId,
        ProtocolV2FrameFlags flags,
        ServerRequestEnvelope request,
        CancellationToken moduleCancellation,
        NStudyMethodFacts facts,
        NStudyServerBindings.Use binding,
        StripedLongMap<ServerCallCancellationState> requestCancellationMap,
        CancellationToken serverLoopToken,
        ServerCallCancellationState? callState,
        ServerDispatchPermit requestOwner,
        IRpcByteBufferWriter? decodedRequestOwner)
    {
        DetachedResponseHandoff handoff = default;
        return ContinueRpcDispatchCore(connection, requestId, flags, request, moduleCancellation,
            facts, binding, requestCancellationMap, serverLoopToken, callState, requestOwner,
            decodedRequestOwner, ref handoff);
    }

    private ValueTask ContinueRpcDispatchCore(
        ServerConnectionState connection,
        long requestId,
        ProtocolV2FrameFlags flags,
        ServerRequestEnvelope request,
        CancellationToken moduleCancellation,
        NStudyMethodFacts facts,
        NStudyServerBindings.Use binding,
        StripedLongMap<ServerCallCancellationState> requestCancellationMap,
        CancellationToken serverLoopToken,
        ServerCallCancellationState? callState,
        ServerDispatchPermit requestOwner,
        IRpcByteBufferWriter? decodedRequestOwner,
        ref DetachedResponseHandoff handoff)
    {
        var session = connection.Session;
        var method = facts.Descriptor;
        var isCancellable = (flags & ProtocolV2FrameFlags.Cancellable) != 0;
        var hasReturnPayload = (flags & ProtocolV2FrameFlags.HasReturn) != 0;

        if (IsDeadlineExceeded(request.RpcDeadline))
        {
            session.ReturnDecodedPayload(decodedRequestOwner);
            decodedRequestOwner = null;
            var exception = new SharpLinkException(
                SharpLinkErrorCode.DeadlineExceeded,
                "Request deadline exceeded before dispatch.");
            CompleteFailedRequestStreams(session, requestId, exception);
            var responseSend = session.SendRpcErrorWithBackpressureAsync(
                requestId, exception, connection.ConnectionToken);
            return ReleaseDispatchResourcesAfterResponseAsync(
                responseSend,
                callState,
                requestId,
                requestCancellationMap,
                connection,
                requestOwner);
        }

        if (serverLoopToken.IsCancellationRequested)
        {
            session.ReturnDecodedPayload(decodedRequestOwner);
            decodedRequestOwner = null;
            var exception = new SharpLinkException(
                SharpLinkErrorCode.ConnectionClosed,
                "Connection closed before dispatch.");
            CompleteFailedRequestStreams(session, requestId, exception);
            ReleaseDispatchResources(
                callState,
                requestId,
                requestCancellationMap,
                connection,
                requestOwner);
            return ValueTask.FromException(exception);
        }

        if (callState is not null)
        {
            // Cancellation and Reserved -> Active share one terminal gate. If cancellation wins
            // before activation, no generated stub or user code may run even when provider decode
            // completed successfully. Once activation wins, later cancellation keeps the existing
            // cooperative/non-cooperative handler semantics below.
            if (!callState.TryActivateRequest(requestOwner))
            {
                session.ReturnDecodedPayload(decodedRequestOwner);
                decodedRequestOwner = null;
                var exception = MapServerCancellationException(callState, request.RpcDeadline);
                CompleteFailedRequestStreams(session, requestId, exception);
                _ = TryClaimCallCompletion(callState);
                var responseSend = callState.Reason == ServerCallCancellationReason.ModuleDraining
                    ? TrySendModuleDrainError(
                        callState,
                        session,
                        requestId,
                        connection.ConnectionToken)
                    : session.SendRpcErrorWithBackpressureAsync(
                        requestId,
                        exception,
                        connection.ConnectionToken);
                return ReleaseDispatchResourcesAfterResponseAsync(
                    responseSend,
                    callState,
                    requestId,
                    requestCancellationMap,
                    connection,
                    requestOwner);
            }
        }
        else
        {
            requestOwner.Activate();
        }

        var supportsCooperativeCancellation =
            (isCancellable || moduleCancellation.CanBeCanceled) &&
            method.SupportsCancellation;
        callState ??= CreateTrackedCallState(
            connection,
            requestId,
            request.RpcDeadline,
            serverLoopToken,
            moduleCancellation,
            supportsCooperativeCancellation,
            requestCancellationMap);
        if (method.HasClientStreams || method.Kind is RpcMethodKind.ServerStreaming or RpcMethodKind.DuplexStreaming)
        {
            callState = EnsureTrackedCallState(
                connection, callState, requestId, request.RpcDeadline,
                serverLoopToken, moduleCancellation, requestCancellationMap);
            if (method.HasClientStreams)
                callState.SetEarlyInputStreamCount(method.ClientStreamCount);
        }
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

        if (!hasReturnPayload)
        {
            var callContext = CreateCallContextIfNeeded(
                connection, method, requestId,
                request.RpcDeadline, request.Metadata, invokeToken, facts.CanOmitCallContext, facts.UsesCallContextValue);
            try
            {
                using var callContextScope = callContext is null ? default : SharpLinkCallContext.Push(callContext);
                var invokeTask = InvokeServiceWithResponseHandoffAsync(
                    connection, session, facts, binding, callState, requestId,
                    request.Arguments, output: null, invokeToken, callContext, out var acknowledgementHandoff,
                    allowMetricsHandoff: false, request.RpcDeadline, request.Metadata,
                    allowScopedContinuation: handoff.Enabled && method.Kind == RpcMethodKind.Unary &&
                        callContext is not (null or SharpLinkServerInvocationContext),
                    allowRuntimeScopedContinuation: handoff.MayDeferRuntimeScope &&
                        method.Kind == RpcMethodKind.Unary && !supportsCooperativeCancellation &&
                        callContext is not (null or SharpLinkServerInvocationContext));
                var scope = acknowledgementHandoff.DeferredServiceScope;
                if (scope.Context is not null || !TryConsumeCompletedDispatch(invokeTask))
                {
                    try
                    {
                        callState = EnsureTrackedCallState(
                            connection, callState, requestId, request.RpcDeadline,
                            serverLoopToken, moduleCancellation, requestCancellationMap);
                    }
                    catch
                    {
                        if (scope.Context is { } failedTrackingScope)
                        {
                            var tail = RestoreDeferredServiceScope(invokeTask, scope.Lease, failedTrackingScope);
                            _ = ObserveServerCallAsync(tail, default);
                        }
                        else
                        {
                            // Tracking failed before a response owner could consume the started tail.
                            _ = AwaitDispatchAsync(invokeTask, requestId);
                        }
                        throw;
                    }
                    if ((scope.Context is not null ||
                         (acknowledgementHandoff.HasRuntimeCallScope && !invokeTask.IsCompleted)) &&
                        ExecutionContext.Capture() is { } readyContext)
                    {
                        if (scope.Context is { } scopeContext)
                            callState.DeferServiceScope(scope.Lease, scopeContext);
                        // Even without a payload, the physical ACK waits for invocation and scope cleanup.
                        callState.ArmDetachedResponse();
                        handoff.State = callState;
                        callState.PrepareReadyInvocation(
                            invokeTask, connection, requestCancellationMap, writer: null, packet: default,
                            requestOwner, request.Metadata, method, invokeToken, readyContext, callContext);
                        handoff.ReadyInvocation = true;
                        return ValueTask.CompletedTask;
                    }
                    if (scope.Context is { } fallbackScopeContext)
                        invokeTask = RestoreDeferredServiceScope(invokeTask, scope.Lease, fallbackScopeContext);
                    if (handoff.Enabled && method.Kind == RpcMethodKind.ServerStreaming && !invokeTask.IsCompleted)
                    {
                        // The inner no-return continuation still owns the terminal, heap permit
                        // and physical output. Transfer only the read loop's receipt and scope.
                        callState.ArmDetachedResponse();
                        handoff.State = callState;
                    }
                    return AwaitDispatchRpcNoReturnAsync(
                        invokeTask,
                        session,
                        requestId,
                        callState,
                        requestCancellationMap,
                        connection,
                        callContext, request.Metadata,
                        method,
                        invokeToken,
                        requestOwner);
                }
                if (callContext is SharpLinkServerInvocationContext
                    {
                        Status: SharpLinkInvocationStatus.Pending
                    } interceptorContext)
                    interceptorContext.Status = SharpLinkInvocationStatus.Succeeded;
                var responseSend = ValueTask.CompletedTask;
                if (TryClaimCallCompletion(callState, request.RpcDeadline, serverLoopToken))
                {
                    responseSend = session.SendPacketWithBackpressureAsync(
                        ProtocolV2FrameType.Response,
                        ProtocolV2FrameFlags.None,
                        requestId,
                        connection.ConnectionToken);
                }
                else
                {
                    responseSend = TrySendModuleDrainError(
                        callState, session, requestId, connection.ConnectionToken);
                }
                return ReleaseDispatchResourcesAfterResponseAsync(
                    responseSend,
                    callState,
                    requestId,
                    requestCancellationMap,
                    connection,
                    requestOwner);
            }
            catch (OperationCanceledException exception)
            {
                CompleteFailedRequestStreams(session, requestId, exception);
                var responseSend = ValueTask.CompletedTask;
                if (TryClaimCallCompletion(callState, request.RpcDeadline, serverLoopToken))
                {
                    responseSend = session.SendRpcErrorWithBackpressureAsync(
                        requestId,
                        MapServerCancellationException(callState, request.RpcDeadline),
                        connection.ConnectionToken);
                }
                else
                {
                    responseSend = TrySendModuleDrainError(
                        callState, session, requestId, connection.ConnectionToken);
                }
                return ReleaseDispatchResourcesAfterResponseAsync(
                    responseSend,
                    callState,
                    requestId,
                    requestCancellationMap,
                    connection,
                    requestOwner);
            }
            catch (Exception exception)
            {
                CompleteFailedRequestStreams(session, requestId, exception);
                var responseSend = ValueTask.CompletedTask;
                if (TryClaimCallCompletion(callState, request.RpcDeadline, serverLoopToken))
                {
                    responseSend = session.SendRpcErrorWithBackpressureAsync(
                        requestId,
                        MapServiceException(
                            exception,
                            callContext ?? connection.GetCallContextSnapshot(request.RpcDeadline, request.Metadata),
                            session,
                            method,
                            requestId,
                            invokeToken),
                        connection.ConnectionToken);
                }
                else
                {
                    responseSend = TrySendModuleDrainError(
                        callState, session, requestId, connection.ConnectionToken);
                }
                return ReleaseDispatchResourcesAfterResponseAsync(
                    responseSend,
                    callState,
                    requestId,
                    requestCancellationMap,
                    connection,
                    requestOwner);
            }
        }

        var writer = session.RentFrameWriter();
        var ownsWriter = true;
        var token = writer.BeginPacket(
            ProtocolV2FrameType.Response, ProtocolV2FrameFlags.None, unchecked((ulong)requestId));
        var responseCallContext = CreateCallContextIfNeeded(
            connection, method, requestId,
            request.RpcDeadline, request.Metadata, invokeToken, facts.CanOmitCallContext, facts.UsesCallContextValue);
        var invocationHandoff = default(ServiceInvocationHandoff);
        try
        {
            using var callContextScope = responseCallContext is null ? default :
                SharpLinkCallContext.PushDirectUnary(responseCallContext,
                    restoreRequestLogParent: handoff.HasRequestLogAmbient &&
                        method.Kind == RpcMethodKind.Unary && responseCallContext is not SharpLinkServerInvocationContext);
            var invokeTask = InvokeServiceWithResponseHandoffAsync(
                connection, session, facts, binding, callState, requestId,
                request.Arguments, writer, invokeToken, responseCallContext, out invocationHandoff,
                allowMetricsHandoff: true, request.RpcDeadline, request.Metadata,
                allowScopedContinuation: handoff.Enabled &&
                    responseCallContext is not (null or SharpLinkServerInvocationContext),
                allowRuntimeScopedContinuation: handoff.MayDeferRuntimeScope &&
                    method.Kind == RpcMethodKind.Unary && !supportsCooperativeCancellation &&
                    responseCallContext is not (null or SharpLinkServerInvocationContext));
            // The generated inline response returns default. A suspended writer may already have
            // finished by this check; consume its source before transferring ownership of the frame.
            if (invokeTask != ValueTask.CompletedTask)
            {
                var serviceScope = invocationHandoff.DeferredServiceScope;
                var hasDeferredScope = serviceScope.Context is not null;
                if (hasDeferredScope || !invokeTask.IsCompletedSuccessfully)
                {
                    try
                    {
                        callState = EnsureTrackedCallState(
                            connection, callState, requestId, request.RpcDeadline,
                            serverLoopToken, moduleCancellation, requestCancellationMap);
                    }
                    catch
                    {
                        if (serviceScope.Context is { } failedTrackingScope)
                        {
                            // Tracking could not be established; the independent tail still joins the handler and disposal.
                            var tail = RestoreDeferredServiceScope(invokeTask, serviceScope.Lease, failedTrackingScope);
                            _ = ObserveServerCallAsync(tail, default);
                        }
                        // If response ownership cannot be established, retain the old independent
                        // invocation observer instead of abandoning a transferred metric scope.
                        else if (invocationHandoff.DeferredMetrics.IsEnabled)
                        {
                            _ = ObserveServerCallAsync(invokeTask, invocationHandoff.DeferredMetrics);
                            invocationHandoff.DeferredMetrics = default;
                        }
                        else
                        {
                            // No deferred scope or metrics observer owns this started tail.
                            _ = AwaitDispatchAsync(invokeTask, requestId);
                        }
                        throw;
                    }
                    // The pending response already owns callState. Retain the metric scope
                    // there, not in every pooled response state machine (including Meter Off).
                    callState.AttachDeferredMetrics(ref invocationHandoff.DeferredMetrics);
                    if (serviceScope.Context is { } scopeContext)
                        callState.DeferServiceScope(serviceScope.Lease, scopeContext);
                    var runtimeReadyContext = invocationHandoff.HasRuntimeCallScope &&
                        (hasDeferredScope || !invokeTask.IsCompleted) ? ExecutionContext.Capture() : null;
                    if (runtimeReadyContext is not null || (handoff.Enabled &&
                        (hasDeferredScope || !supportsCooperativeCancellation && !invokeTask.IsCompleted)))
                    {
                        // Arm before the inner response can clean up/return the state.
                        // Cooperative Unary may join only an actually deferred static scope
                        // on its existing cancellation owner.
                        callState.ArmDetachedResponse();
                        handoff.State = callState;
                        // A detached scope is joined by the existing owner before the response starts.
                        if ((runtimeReadyContext is not null || responseCallContext is null ||
                            invocationHandoff.HasStaticCallScope) &&
                            (runtimeReadyContext ?? ExecutionContext.Capture()) is { } readyContext)
                        {
                            callState.PrepareReadyInvocation(
                                invokeTask, connection, requestCancellationMap, writer,
                                token, requestOwner, request.Metadata, method, invokeToken, readyContext,
                                responseCallContext);
                            handoff.ReadyInvocation = true;
                            return ValueTask.CompletedTask;
                        }
                    }
                    if (hasDeferredScope)
                        invokeTask = callState.RestoreDeferredServiceScope(invokeTask);
                    return AwaitDispatchRpcAsync(
                        invokeTask,
                        session,
                        requestId,
                        writer,
                        token,
                        callState,
                        requestCancellationMap,
                        connection,
                        responseCallContext, request.Metadata,
                        method,
                        invokeToken,
                        requestOwner);
                }
                invokeTask.GetAwaiter().GetResult();
            }
            CompleteDeferredServerMetrics(ref invocationHandoff.DeferredMetrics);
            if (responseCallContext is SharpLinkServerInvocationContext
                {
                    Status: SharpLinkInvocationStatus.Pending
                } interceptorContext)
                interceptorContext.Status = SharpLinkInvocationStatus.Succeeded;
            if (!TryClaimCallCompletion(callState, request.RpcDeadline, serverLoopToken))
            {
                _runtimeContext.Buffers.Return(writer);
                ownsWriter = false;
                var drainErrorSend = TrySendModuleDrainError(
                    callState, session, requestId, connection.ConnectionToken);
                return ReleaseDispatchResourcesAfterResponseAsync(
                    drainErrorSend,
                    callState,
                    requestId,
                    requestCancellationMap,
                    connection,
                    requestOwner);
            }
            writer.EndPacket(token);
            ownsWriter = false;
            var responseSend = session
                .SendPacketWithBackpressureAsync(writer, connection.ConnectionToken);
            return CompletePayloadResponseAndReleaseDispatchResourcesAsync(
                responseSend,
                session,
                callState,
                requestId,
                requestCancellationMap,
                connection,
                requestOwner);
        }
        catch (OperationCanceledException exception)
        {
            CompleteDeferredServerMetrics(ref invocationHandoff.DeferredMetrics, exception);
            callState?.CompleteDeferredMetrics(exception);
            CompleteFailedRequestStreams(session, requestId, exception);
            if (!ownsWriter)
                throw;

            _runtimeContext.Buffers.Return(writer);
            var responseSend = ValueTask.CompletedTask;
            if (TryClaimCallCompletion(callState, request.RpcDeadline, serverLoopToken))
            {
                responseSend = session.SendRpcErrorWithBackpressureAsync(
                    requestId,
                    MapServerCancellationException(callState, request.RpcDeadline),
                    connection.ConnectionToken);
            }
            else
            {
                responseSend = TrySendModuleDrainError(
                    callState, session, requestId, connection.ConnectionToken);
            }
            return ReleaseDispatchResourcesAfterResponseAsync(
                responseSend,
                callState,
                requestId,
                requestCancellationMap,
                connection,
                requestOwner);
        }
        catch (Exception exception)
        {
            CompleteDeferredServerMetrics(ref invocationHandoff.DeferredMetrics, exception);
            callState?.CompleteDeferredMetrics(exception);
            CompleteFailedRequestStreams(session, requestId, exception);
            if (!ownsWriter)
            {
                if (exception is SharpLinkCompressionProviderException compressionException)
                {
                    var compressionErrorSend = session.SendRpcErrorWithBackpressureAsync(
                        requestId, compressionException, connection.ConnectionToken);
                    return ReleaseDispatchResourcesAfterResponseAsync(
                        compressionErrorSend,
                        callState,
                        requestId,
                        requestCancellationMap,
                        connection,
                        requestOwner);
                }
                throw;
            }

            _runtimeContext.Buffers.Return(writer);
            var responseSend = ValueTask.CompletedTask;
            if (TryClaimCallCompletion(callState, request.RpcDeadline, serverLoopToken))
            {
                responseSend = session.SendRpcErrorWithBackpressureAsync(
                    requestId,
                    MapServiceException(
                        exception,
                        responseCallContext ?? connection.GetCallContextSnapshot(request.RpcDeadline, request.Metadata),
                        session,
                        method,
                        requestId,
                        invokeToken),
                    connection.ConnectionToken);
            }
            else
            {
                responseSend = TrySendModuleDrainError(
                    callState, session, requestId, connection.ConnectionToken);
            }
            return ReleaseDispatchResourcesAfterResponseAsync(
                responseSend,
                callState,
                requestId,
                requestCancellationMap,
                connection,
                requestOwner);
        }
    }
}
