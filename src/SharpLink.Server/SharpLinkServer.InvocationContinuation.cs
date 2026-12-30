using System.Runtime.CompilerServices;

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
        PreparedMethodFacts facts,
        ServerPreparedBindings.Use binding,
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
        in ServerRequestEnvelope request,
        CancellationToken moduleCancellation,
        in PreparedMethodFacts facts,
        ServerPreparedBindings.Use binding,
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

        bool deadlineExceeded;
        try { deadlineExceeded = IsDeadlineExceeded(request.RpcDeadline); }
        catch (Exception failure)
        {
            // The permit is reserved and the decoded payload has not moved to the call yet.
            ReleaseFailedInvocationSetup(failure, decodedRequestOwner, callState, requestId,
                requestCancellationMap, connection, requestOwner);
            throw;
        }
        if (deadlineExceeded)
        {
            ValueTask responseSend;
            try
            {
                session.ReturnDecodedPayload(decodedRequestOwner);
                var error = ResolveExpiredDispatchError(callState);
                session.StreamManager.CompleteRequestStreams(requestId, error.Code, error.Message, error.DetailCode);
                responseSend = session.SendRpcErrorWithBackpressureAsync(
                    requestId, error.Code, error.DetailCode, error.Message, connection.ConnectionToken);
            }
            catch (Exception failure)
            {
                // The response owner must also release the permit when a stream fails to drain.
                responseSend = ValueTask.FromException(failure);
            }
            return ReleaseDispatchResourcesAfterResponseAsync(
                responseSend, callState, requestId, requestCancellationMap, connection, requestOwner);
        }

        if (serverLoopToken.IsCancellationRequested)
        {
            var exception = new SharpLinkException(
                SharpLinkErrorCode.ConnectionClosed,
                "Connection closed before dispatch.");
            try
            {
                session.ReturnDecodedPayload(decodedRequestOwner);
                CompleteFailedRequestStreams(session, requestId, exception);
            }
            finally
            {
                ReleaseDispatchResources(callState, requestId, requestCancellationMap, connection, requestOwner);
            }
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
                ValueTask responseSend;
                try
                {
                    session.ReturnDecodedPayload(decodedRequestOwner);
                    var exception = MapServerCancellationException(callState, request.RpcDeadline);
                    CompleteFailedRequestStreams(session, requestId, exception);
                    _ = TryClaimCallCompletion(callState);
                    responseSend = callState.Reason == ServerCallCancellationReason.ModuleDraining
                        ? TrySendModuleDrainError(callState, session, requestId, connection.ConnectionToken)
                        : session.SendRpcErrorWithBackpressureAsync(requestId, exception, connection.ConnectionToken);
                }
                catch (Exception failure)
                {
                    responseSend = ValueTask.FromException(failure);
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
        else
        {
            requestOwner.Activate();
        }

        var supportsCooperativeCancellation =
            (isCancellable || moduleCancellation.CanBeCanceled) &&
            method.SupportsCancellation;
        callState ??= CreateActiveCallStateIfNeeded(
            connection,
            requestId,
            request.RpcDeadline,
            serverLoopToken,
            moduleCancellation,
            supportsCooperativeCancellation,
            requestCancellationMap,
            requestOwner,
            trackStreams: method.HasClientStreams ||
                method.Kind is RpcMethodKind.ServerStreaming or RpcMethodKind.DuplexStreaming);
        if (method.HasClientStreams)
            callState!.SetEarlyInputStreamCount(method.ClientStreamCount);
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

        // Even a server stream without a user CancellationToken is cancellable
        // on the wire. Its existing active state must be visible to the reader
        // before it can advance to a Cancel in this same batch.
        if (connection.DispatchPeerCalls && handoff.Enabled && !method.HasClientStreams &&
            !request.RpcDeadline.HasValue && request.Metadata is null && connection.AuthenticationContext is null &&
            _exceptionMapper is DefaultRpcExceptionMapper &&
            (hasReturnPayload && method.Kind == RpcMethodKind.Unary && facts.CanOmitCallContext &&
                callState is null && !isCancellable && !method.SupportsCancellation ||
             !hasReturnPayload && method.Kind == RpcMethodKind.ServerStreaming &&
                callState is not null && supportsCooperativeCancellation))
        {
            try
            {
                handoff.Peer = PreparePeerDispatch(connection, requestId, request, facts, binding,
                    requestCancellationMap, serverLoopToken, requestOwner, callState);
                if (handoff.Peer is not null)
                    return default;
            }
            catch (Exception error)
            {
                return CompleteSyncInvocationFailure(error, session, requestId, callState,
                    requestCancellationMap, connection, null, request, method, invokeToken, serverLoopToken, requestOwner);
            }
        }

        return DispatchActivatedRpc(connection, requestId, request, moduleCancellation, facts, binding,
            requestCancellationMap, serverLoopToken, callState, requestOwner, invokeToken,
            supportsCooperativeCancellation, hasReturnPayload, ref handoff);
    }

    private ValueTask DispatchActivatedRpc(
        ServerConnectionState connection, long requestId, in ServerRequestEnvelope request,
        CancellationToken moduleCancellation, in PreparedMethodFacts facts, ServerPreparedBindings.Use binding,
        StripedLongMap<ServerCallCancellationState> requestCancellationMap, CancellationToken serverLoopToken,
        ServerCallCancellationState? callState, ServerDispatchPermit requestOwner, CancellationToken invokeToken,
        bool supportsCooperativeCancellation, bool hasReturnPayload, ref DetachedResponseHandoff handoff,
        PeerDispatch? admittedPeer = null)
    {
        var method = facts.Descriptor;
        var session = connection.Session;
        RpcServerInterceptorSnapshot interceptors;
        if (!hasReturnPayload)
        {
            SharpLinkCallContextSnapshot? callContext;
            try
            {
                callContext = admittedPeer is not null ? admittedPeer.GetContext(out interceptors) : CreateCallContext(
                    connection, method, requestId,
                    request.RpcDeadline, request.Metadata, out interceptors, facts.CanOmitCallContext, facts.UsesCallContextValue);
            }
            catch (Exception failure)
            {
                ReleaseFailedInvocationSetup(failure, null, callState, requestId, requestCancellationMap,
                    connection, requestOwner);
                throw;
            }
            try
            {
                var invokeTask = InvokeServiceWithResponseHandoffAsync(
                    connection, session, facts, binding, callState, in requestOwner, requestId,
                    request.Arguments, output: null, invokeToken, callContext, in interceptors, out var acknowledgementHandoff,
                    allowResponseHandoff: false, request.RpcDeadline, request.Metadata,
                    allowScopedContinuation: handoff.Enabled && method.Kind == RpcMethodKind.Unary &&
                        callContext is not null,
                    allowRuntimeScopedContinuation: handoff.MayDeferRuntimeScope &&
                        method.Kind == RpcMethodKind.Unary &&
                        callContext is not null, admittedPeer: admittedPeer?.Invocation.Registration);
                if (admittedPeer is not null)
                    invokeTask = admittedPeer.FinishInvocation(invokeTask);
                var scope = acknowledgementHandoff.DeferredServiceScope;
                if (scope.Context is not null || !invokeTask.IsCompleted)
                {
                    try
                    {
                        callState = EnsureTrackedCallState(
                            connection, callState, requestId, request.RpcDeadline,
                            serverLoopToken, moduleCancellation, requestCancellationMap);
                    }
                    catch (Exception trackingError)
                    {
                        return CompleteFailedTrackedDispatchAsync(
                            trackingError, invokeTask, acknowledgementHandoff, writer: null,
                            connection, requestId, requestCancellationMap, requestOwner, request.RpcDeadline,
                            serverLoopToken, callContext, request.Metadata, method, invokeToken);
                    }
                    // An inline Call handler can already have started async scope disposal.
                    var hasPendingScopedTail = scope.Context is not null ||
                        ((acknowledgementHandoff.HasStaticCallScope ||
                          (!supportsCooperativeCancellation && acknowledgementHandoff.HasRuntimeCallScope)) &&
                         !invokeTask.IsCompleted);
                    if (hasPendingScopedTail && ExecutionContext.Capture() is { } readyContext)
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
                if (invokeTask != ValueTask.CompletedTask)
                {
                    if (TryExtractCompletedFault(ref invokeTask, out var syncFault))
                        return CompleteSyncInvocationFailure(
                            syncFault!, session, requestId, callState, requestCancellationMap,
                            connection, callContext, request, method, invokeToken, serverLoopToken, requestOwner);
                    invokeTask.GetAwaiter().GetResult();
                }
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
            catch (Exception exception)
            {
                admittedPeer?.ReleaseArguments();
                return CompleteSyncInvocationFailure(
                    exception, session, requestId, callState, requestCancellationMap,
                    connection, callContext, request, method, invokeToken, serverLoopToken, requestOwner);
            }
        }

        IRpcByteBufferWriter? writer = null;
        PacketToken token;
        SharpLinkCallContextSnapshot? responseCallContext;
        try
        {
            writer = session.RentFrameWriter();
            token = writer.BeginPacket(
                ProtocolV2FrameType.Response, ProtocolV2FrameFlags.None, unchecked((ulong)requestId));
            responseCallContext = admittedPeer is not null ? admittedPeer.GetContext(out interceptors) : CreateCallContext(
                connection, method, requestId,
                request.RpcDeadline, request.Metadata, out interceptors, facts.CanOmitCallContext, facts.UsesCallContextValue);
        }
        catch (Exception failure)
        {
            ReleaseFailedInvocationSetup(failure, writer, callState, requestId, requestCancellationMap,
                connection, requestOwner);
            throw;
        }
        var ownsWriter = true;
        var invocationHandoff = default(ServiceInvocationHandoff);
        try
        {
            var invokeTask = InvokeServiceWithResponseHandoffAsync(
                connection, session, facts, binding, callState, in requestOwner, requestId,
                request.Arguments, writer, invokeToken, responseCallContext, in interceptors, out invocationHandoff,
                allowResponseHandoff: true, request.RpcDeadline, request.Metadata,
                allowScopedContinuation: handoff.Enabled &&
                    responseCallContext is not null,
                allowRuntimeScopedContinuation: handoff.MayDeferRuntimeScope &&
                    method.Kind == RpcMethodKind.Unary &&
                    responseCallContext is not null, admittedPeer: admittedPeer?.Invocation.Registration);
            if (admittedPeer is not null)
                invokeTask = admittedPeer.FinishInvocation(invokeTask);
            // Inline execution has no receipt, including when the tracked invocation
            // caught a synchronous failure. Consume any actual source before handing off the frame.
            var syncFailure = invocationHandoff.SynchronousFailure;
            if (invokeTask != ValueTask.CompletedTask)
            {
                var serviceScope = invocationHandoff.DeferredServiceScope;
                var hasDeferredScope = serviceScope.Context is not null;
                if (hasDeferredScope || !invokeTask.IsCompleted)
                {
                    try
                    {
                        callState = EnsureTrackedCallState(
                            connection, callState, requestId, request.RpcDeadline,
                            serverLoopToken, moduleCancellation, requestCancellationMap);
                    }
                    catch (Exception trackingError)
                    {
                        // The cold owner, not the caller catch, returns the writer after the tail.
                        return CompleteFailedTrackedDispatchAsync(
                            trackingError, invokeTask, invocationHandoff, writer,
                            connection, requestId, requestCancellationMap, requestOwner, request.RpcDeadline,
                            serverLoopToken, responseCallContext, request.Metadata, method, invokeToken);
                    }
                    // The pending response already owns callState. Retain the metric scope
                    // there, not in every pooled response state machine (including Meter Off).
                    callState.AttachDeferredMetrics(ref invocationHandoff.DeferredMetrics);
                    if (serviceScope.Context is { } scopeContext)
                        callState.DeferServiceScope(serviceScope.Lease, scopeContext);
                    var runtimeReadyContext = invocationHandoff.HasRuntimeCallScope &&
                        (hasDeferredScope || (!supportsCooperativeCancellation && !invokeTask.IsCompleted))
                            ? ExecutionContext.Capture() : null;
                    if (runtimeReadyContext is not null || (handoff.Enabled &&
                        (hasDeferredScope || !supportsCooperativeCancellation && !invokeTask.IsCompleted)))
                    {
                        // Arm before the inner response can clean up/return the state.
                        // Cooperative Unary may join only an actually deferred scope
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
                if (!TryExtractCompletedFault(ref invokeTask, out syncFailure))
                    invokeTask.GetAwaiter().GetResult();
            }
            if (syncFailure is not null)
            {
                CompleteDeferredServerMetrics(ref invocationHandoff.DeferredMetrics, syncFailure);
                callState?.CompleteDeferredMetrics(syncFailure);
                ownsWriter = false;
                return CompleteSyncInvocationFailure(
                    syncFailure, session, requestId, callState, requestCancellationMap,
                    connection, responseCallContext, request, method, invokeToken, serverLoopToken, requestOwner, writer);
            }
            CompleteDeferredServerMetrics(ref invocationHandoff.DeferredMetrics);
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
                .SendPacketWithBackpressureAsync(writer, connection.ConnectionToken, responseRequestId: requestId);
            return CompletePayloadResponseAndReleaseDispatchResourcesAsync(
                responseSend,
                session,
                callState,
                requestId,
                requestCancellationMap,
                connection,
                requestOwner);
        }
        catch (Exception exception)
        {
            admittedPeer?.ReleaseArguments();
            CompleteDeferredServerMetrics(ref invocationHandoff.DeferredMetrics, exception);
            callState?.CompleteDeferredMetrics(exception);
            if (ownsWriter)
                return CompleteSyncInvocationFailure(
                    exception, session, requestId, callState, requestCancellationMap,
                    connection, responseCallContext, request, method, invokeToken, serverLoopToken, requestOwner, writer);

            CompleteFailedRequestStreams(session, requestId, exception);
            if (exception is not SharpLinkCompressionProviderException compressionException)
                throw;

            var compressionErrorSend = session.SendRpcErrorWithBackpressureAsync(
                requestId, compressionException, connection.ConnectionToken);
            return ReleaseDispatchResourcesAfterResponseAsync(
                compressionErrorSend, callState, requestId, requestCancellationMap, connection, requestOwner);
        }
    }

    // Before invocation, a clock or endpoint read can fail while dispatch owns
    // input routes and either a decoded payload or a response writer.
    private void ReleaseFailedInvocationSetup(
        Exception failure, IRpcByteBufferWriter? writer, ServerCallCancellationState? callState,
        long requestId, StripedLongMap<ServerCallCancellationState> requestCancellationMap,
        ServerConnectionState connection, ServerDispatchPermit requestOwner)
    {
        List<Exception>? cleanup = null;
        try { CompleteFailedRequestStreams(connection.Session, requestId, failure); }
        catch (Exception error) { (cleanup ??= [failure]).Add(error); }
        if (writer is not null)
        {
            try { _runtimeContext.Buffers.Return(writer); }
            catch (Exception error) { (cleanup ??= [failure]).Add(error); }
        }
        try { ReleaseDispatchResources(callState, requestId, requestCancellationMap, connection, requestOwner); }
        catch (Exception error) { (cleanup ??= [failure]).Add(error); }
        if (cleanup is not null)
            throw PreserveSetupProtocolViolation(failure, new DispatchCleanupFailures(cleanup));
    }

    // Keep the close decision and its classification at the request boundary,
    // while retaining both the original violation and secondary cleanup errors.
    private static Exception PreserveSetupProtocolViolation(Exception primary, Exception combined)
        => !ReferenceEquals(primary, combined) &&
           primary is SharpLinkException { Code: SharpLinkErrorCode.ProtocolViolation } violation
            ? new SharpLinkProtocolViolationException(SharpLinkProtocolViolationException.Classify(violation),
                "Dispatch failed before invocation and cleanup also failed.", combined)
            : combined;

    private static bool TryExtractCompletedFault(ref ValueTask task, out Exception? exception)
    {
        if (task.IsFaulted)
        {
            // AsTask consumes a source-backed receipt. Even an unexpected
            // non-faulted conversion must be consumed through the replacement.
            var faultTask = task.AsTask();
            task = new ValueTask(faultTask);
            if (faultTask.Exception is { InnerException: { } inner })
            {
                exception = inner;
                return true;
            }
        }
        exception = null;
        return false;
    }

    private ValueTask CompleteSyncInvocationFailure(
        Exception exception, RpcSession session, long requestId, ServerCallCancellationState? callState,
        StripedLongMap<ServerCallCancellationState> requestCancellationMap, ServerConnectionState connection,
        SharpLinkCallContextSnapshot? callContext, ServerRequestEnvelope request, RpcMethodDescriptor method,
        CancellationToken invokeToken, CancellationToken serverLoopToken, ServerDispatchPermit requestOwner,
        IRpcByteBufferWriter? writer = null)
    {
        ValueTask responseSend;
        try
        {
            try { CompleteFailedRequestStreams(session, requestId, exception); }
            finally
            {
                if (writer is not null)
                    _runtimeContext.Buffers.Return(writer);
            }
            if (!TryClaimCallCompletion(callState, request.RpcDeadline, serverLoopToken))
                responseSend = TrySendModuleDrainError(callState, session, requestId, connection.ConnectionToken);
            else if (exception is OperationCanceledException)
                responseSend = SendServerCancellationAsync(
                    session, requestId, callState, request.RpcDeadline, connection.ConnectionToken);
            else
                responseSend = session.SendRpcErrorWithBackpressureAsync(
                    requestId,
                    MapServiceException(exception, callContext, connection, request.RpcDeadline,
                        request.Metadata, session, method, requestId, invokeToken),
                    connection.ConnectionToken);
        }
        catch (Exception failure)
        {
            // Mapping and abandonment logging can run application code. Hand the
            // failure to the response owner without re-entering the service catch.
            responseSend = ValueTask.FromException(failure);
        }
        return ReleaseDispatchResourcesAfterResponseAsync(
            responseSend, callState, requestId, requestCancellationMap, connection, requestOwner);
    }

    internal static ValueTask FinishGeneratedInputInvocationAsync(
        ValueTask invocation, ServerGeneratedBridge inputOwner, long requestId)
        // Only default carries no source. A completed source must still be
        // consumed before the inputs can be closed, including on success.
        => invocation == ValueTask.CompletedTask
            ? inputOwner.FinishGeneratedInputsAsync(requestId)
            : AwaitInvocationAndFinishInputsAsync(invocation, inputOwner, requestId);

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private static async ValueTask AwaitInvocationAndFinishInputsAsync(
        ValueTask invocation, ServerGeneratedBridge inputOwner, long requestId)
    {
        try { await invocation.ConfigureAwait(false); }
        catch (Exception failure)
        {
            try { await inputOwner.FinishGeneratedInputsAsync(requestId).ConfigureAwait(false); }
            catch (Exception cleanup) { throw new AggregateException(failure, cleanup); }
            throw;
        }

        await inputOwner.FinishGeneratedInputsAsync(requestId).ConfigureAwait(false);
    }
}
