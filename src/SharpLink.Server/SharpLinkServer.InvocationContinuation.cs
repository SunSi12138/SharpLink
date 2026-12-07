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
                var responseMode = handoff.Enabled && callContext is not (null or SharpLinkServerInvocationContext)
                    ? ResponseHandoffMode.ScopedReady : ResponseHandoffMode.None;
                var invokeTask = InvokeServiceWithResponseHandoffAsync(
                    connection, session, facts, binding, callState, requestId,
                    request.Arguments, output: null, invokeToken, callContext, out var acknowledgementHandoff,
                    responseMode, request.RpcDeadline, request.Metadata);
                if (invokeTask != ValueTask.CompletedTask)
                {
                    var deferredScope = acknowledgementHandoff.DeferredScope;
                    var hasDeferredScope = deferredScope.Context is not null;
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
                            if (hasDeferredScope)
                                _ = RestoreDeferredCallServiceTail(invokeTask, in deferredScope).AsTask();
                            throw;
                        }
                        if (hasDeferredScope)
                        {
                            if (ExecutionContext.Capture() is { } readyContext)
                            {
                                callState.ArmDetachedResponse();
                                callState.AttachReadyServiceScope(in deferredScope);
                                callState.PrepareReadyInvocation(invokeTask, connection, requestCancellationMap,
                                    writer: null, packet: default, requestOwner, request.Metadata, method, invokeToken,
                                    readyContext, callContext);
                                handoff.State = callState;
                                handoff.ReadyInvocation = true;
                                return ValueTask.CompletedTask;
                            }
                            invokeTask = RestoreDeferredCallServiceTail(invokeTask, in deferredScope);
                        }
                        return AwaitDispatchRpcNoReturnAsync(invokeTask, session, requestId, callState,
                            requestCancellationMap, connection, callContext, request.Metadata, method, invokeToken,
                            requestOwner);
                    }
                    // A source can become ready before this check. Consume it
                    // exactly once, including when the response needs no writer.
                    invokeTask.GetAwaiter().GetResult();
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
            using var callContextScope = responseCallContext is null ? default : SharpLinkCallContext.Push(responseCallContext);
            var responseMode = handoff.Enabled &&
                responseCallContext is not (null or SharpLinkServerInvocationContext)
                ? ResponseHandoffMode.ScopedReady : ResponseHandoffMode.Payload;
            var invokeTask = InvokeServiceWithResponseHandoffAsync(
                connection, session, facts, binding, callState, requestId,
                request.Arguments, writer, invokeToken, responseCallContext, out invocationHandoff,
                responseMode, request.RpcDeadline, request.Metadata);
            // The generated inline response returns default. A suspended writer may already have
            // finished by this check; consume its source before transferring ownership of the frame.
            if (invokeTask != ValueTask.CompletedTask)
            {
                var deferredScope = invocationHandoff.DeferredScope;
                var hasDeferredScope = deferredScope.Context is not null;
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
                        if (hasDeferredScope)
                            _ = RestoreDeferredCallServiceTail(invokeTask, in deferredScope).AsTask();
                        // If response ownership cannot be established, retain the old independent
                        // invocation observer instead of abandoning a transferred metric scope.
                        if (invocationHandoff.DeferredMetrics.IsEnabled)
                        {
                            _ = ObserveServerCallAsync(invokeTask, invocationHandoff.DeferredMetrics);
                            invocationHandoff.DeferredMetrics = default;
                        }
                        throw;
                    }
                    // The pending response already owns callState. Retain the metric scope
                    // there, not in every pooled response state machine (including Meter Off).
                    callState.AttachDeferredMetrics(ref invocationHandoff.DeferredMetrics);
                    if (handoff.Enabled &&
                        (hasDeferredScope || !supportsCooperativeCancellation && !invokeTask.IsCompleted))
                    {
                        // Arm before the inner response can clean up/return the state.
                        // Cooperative calls use this only for a deferred static call
                        // scope, on the call state already owned by cancellation.
                        // Plain uncompressed, unqueued payload Unary is selected above.
                        callState.ArmDetachedResponse();
                        handoff.State = callState;
                        // Join a static Call scope before starting the response helper,
                        // whether the invocation already carries its tail or transfers it here.
                        var canDeferScopedResponse = invocationHandoff.HasStaticCallScope &&
                            responseCallContext is not SharpLinkServerInvocationContext;
                        if ((responseCallContext is null || canDeferScopedResponse) &&
                            ExecutionContext.Capture() is { } readyContext)
                        {
                            if (hasDeferredScope)
                                callState.AttachReadyServiceScope(in deferredScope);
                            callState.PrepareReadyInvocation(
                                invokeTask, connection, requestCancellationMap, writer,
                                token, requestOwner, request.Metadata, method, invokeToken, readyContext,
                                responseCallContext);
                            handoff.ReadyInvocation = true;
                            return ValueTask.CompletedTask;
                        }
                    }
                    if (hasDeferredScope)
                        invokeTask = RestoreDeferredCallServiceTail(invokeTask, in deferredScope);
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
