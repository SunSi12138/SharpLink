using System.Runtime.CompilerServices;

namespace SharpLink.Server;

internal sealed partial class SharpLinkServer
{
    private ValueTask DispatchRpcAsync(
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
        ServerCallCancellationState? admittedCallState = null,
        bool admissionGranted = false,
        ServerRetainedAdmissionPayload? retainedAdmissionPayload = null)
    {
        // Queued admission and existing direct-dispatch callers still await their
        // own result. Only the read loop may transfer a detached response.
        DetachedResponseHandoff handoff = default;
        return DispatchRpcCore(connection, requestId, flags, payload, requestCancellationMap,
            serverLoopToken, admissionProgram, request, in preparation, binding, ref handoff,
            admittedCallState, admissionGranted, retainedAdmissionPayload);
    }

    private ValueTask DispatchRpcCore(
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
        ref DetachedResponseHandoff handoff,
        ServerCallCancellationState? admittedCallState = null,
        bool admissionGranted = false,
        ServerRetainedAdmissionPayload? retainedAdmissionPayload = null)
    {
        var ownsAdmissionProgramUse = admissionProgram is not null && !admissionGranted;
        try
        {
            var session = connection.Session;
            var isCompressed = (flags & ProtocolV2FrameFlags.Compressed) != 0;

            if (IsDeadlineExceeded(request.RpcDeadline))
            {
                ValueTask responseSend;
                try
                {
                    responseSend = session.SendRpcErrorWithBackpressureAsync(
                        requestId,
                        new SharpLinkException(
                            SharpLinkErrorCode.DeadlineExceeded,
                            "Request deadline exceeded before dispatch."),
                        connection.ConnectionToken);
                }
                finally
                {
                    if (admittedCallState is not null)
                        ReleasePendingAdmissionState(session, requestCancellationMap, requestId, admittedCallState);
                }
                return responseSend;
            }
            if (!preparation.IsBound)
            {
                ValueTask responseSend;
                try
                {
                    responseSend = session.SendRpcErrorWithBackpressureAsync(
                        requestId,
                        new SharpLinkException(
                            SharpLinkErrorCode.Unavailable,
                            "The exact private binding is no longer available."),
                        connection.ConnectionToken);
                }
                finally
                {
                    if (admittedCallState is not null)
                        ReleasePendingAdmissionState(session, requestCancellationMap, requestId, admittedCallState);
                }
                return responseSend;
            }
            if (!preparation.AcceptsCalls)
            {
                ValueTask responseSend;
                try
                {
                    responseSend = session.SendRpcErrorWithBackpressureAsync(
                        requestId,
                        new SharpLinkException(
                            SharpLinkErrorCode.Unavailable,
                            "RPC module is draining"),
                        connection.ConnectionToken);
                }
                finally
                {
                    if (admittedCallState is not null)
                        ReleasePendingAdmissionState(session, requestCancellationMap, requestId, admittedCallState);
                }
                return responseSend;
            }
            var facts = preparation.Facts;
            if (!preparation.HasMethod ||
                !IsSupportedPreparedTwoWayShape(facts.Descriptor, flags))
            {
                return session.SendRpcErrorWithBackpressureAsync(requestId,
                    new SharpLinkException(SharpLinkErrorCode.Unimplemented,
                        "This private checkpoint does not support that bound RPC shape."),
                    connection.ConnectionToken);
            }

            var moduleCancellation = preparation.ModuleCancellation;
            if (admissionProgram is not null && !admissionGranted)
            {
                var descriptor = facts.Descriptor;
                // Inline plain unary has neither an admission wait nor a consumer of
                // the private invocation token. Still track the original terminal state.
                bool canHandoffPlainQueue = handoff.Enabled && !isCompressed &&
                    descriptor.Kind == RpcMethodKind.Unary && descriptor.ClientStreamCount == 0 &&
                    !moduleCancellation.CanBeCanceled;
                bool deferQueueCancellation = canHandoffPlainQueue && !descriptor.SupportsCancellation &&
                    (flags & ProtocolV2FrameFlags.Cancellable) == 0 &&
                    admissionProgram.Controller.CanDeferPlainUnaryQueueCancellation;
                bool needsInvocationToken = !deferQueueCancellation &&
                    (admissionProgram.Controller.CanQueueCalls || descriptor.Kind != RpcMethodKind.Unary ||
                        descriptor.HasClientStreams || isCompressed ||
                        (flags & ProtocolV2FrameFlags.Cancellable) != 0 || moduleCancellation.CanBeCanceled);
                admittedCallState = EnsureTrackedCallState(
                    connection,
                    callState: null,
                    requestId,
                    request.RpcDeadline,
                    serverLoopToken,
                    moduleCancellation,
                    requestCancellationMap);
                admittedCallState.AttachAdmissionProgramUse(admissionProgram);
                ownsAdmissionProgramUse = false;
                if (descriptor.HasClientStreams)
                    admittedCallState.SetEarlyInputStreamCount(descriptor.ClientStreamCount);
                ValueTask<AdmissionDecision> admissionTask;
                try
                {
                    admissionTask = admissionProgram.Controller.AcquireAsync(
                        CreateAdmissionContext(connection, descriptor, request),
                        checked((int)payload.Length),
                        allowQueue: true,
                        deadline: request.RpcDeadline,
                        cancellationToken: default,
                        queuedPlainCall: canHandoffPlainQueue ? admittedCallState : null,
                        deferredInvocation: needsInvocationToken ? admittedCallState : null);
                }
                catch (Exception exception)
                {
                    ValueTask responseSend;
                    try
                    {
                        responseSend = PublishAdmissionError(
                            session,
                            requestId,
                            admittedCallState,
                            new SharpLinkException(
                                SharpLinkErrorCode.Internal,
                                "The admission partition selector failed.",
                                exception),
                            connection.ConnectionToken);
                        if (admittedCallState.Reason == ServerCallCancellationReason.Completed)
                            SharpLinkTelemetry.RecordAdmissionRejected("partition", "partition_selector");
                    }
                    finally
                    {
                        ReleasePendingAdmissionState(
                            session, requestCancellationMap, requestId, admittedCallState);
                    }
                    return responseSend;
                }
                if (!admissionTask.IsCompletedSuccessfully)
                {
                    var canUsePlainOwner = !isCompressed && descriptor.Kind == RpcMethodKind.Unary &&
                        descriptor.ClientStreamCount == 0 && !admissionTask.IsCompleted;
                    QueuedAdmissionPayload queuedRetainedPayload;
                    try
                    {
                        if (!TryCopyQueuedAdmissionPayload(payload, flags, canUsePlainOwner,
                                canUsePlainOwner ? GetSmallQueuedMetadata(in request, payload.Length) : null,
                                out queuedRetainedPayload))
                        {
                            return RejectQueuedAdmissionForRetainedBudgetAsync(
                                admissionTask,
                                connection,
                                requestId,
                                requestCancellationMap,
                                admittedCallState,
                                oneWay: false);
                        }
                    }
                    catch (Exception exception)
                    {
                        return FinishRejectedQueuedAdmissionAsync(admissionTask, connection, requestId,
                            requestCancellationMap, admittedCallState, oneWay: false,
                            RollBackQueuedSetup(admittedCallState, exception));
                    }

                    if (TryReserveQueuedAdmissionRequestStreams(
                            connection, requestId, descriptor.ClientStreamCount, admittedCallState,
                            queuedRetainedPayload) is { } reservationFailure)
                    {
                        return FinishRejectedQueuedAdmissionAsync(admissionTask, connection, requestId,
                            requestCancellationMap, admittedCallState, oneWay: false, reservationFailure);
                    }
                    if (handoff.Enabled && !isCompressed && descriptor.Kind == RpcMethodKind.Unary &&
                        !moduleCancellation.CanBeCanceled && !admissionTask.IsCompleted)
                    {
                        var work = new QueuedRpcDispatchWork(admissionTask, queuedRetainedPayload, connection, flags,
                            requestCancellationMap, serverLoopToken, admissionProgram, facts, moduleCancellation);
                        try { admittedCallState.PrepareQueuedRpcDispatch(in work); }
                        catch (Exception exception)
                        {
                            return FinishRejectedQueuedAdmissionAsync(admissionTask, connection, requestId,
                                requestCancellationMap, admittedCallState, oneWay: false,
                                RollBackQueuedSetup(admittedCallState, exception, queuedRetainedPayload));
                        }
                        handoff.State = admittedCallState;
                        handoff.QueuedAdmission = true;
                        return default;
                    }
                    return AwaitRpcAdmissionAsync(
                        admissionTask,
                        queuedRetainedPayload,
                        connection,
                        requestId,
                        flags,
                        requestCancellationMap,
                        serverLoopToken,
                        admittedCallState,
                        admissionProgram,
                        binding,
                        facts,
                        moduleCancellation);
                }

                var decision = admissionTask.Result;
                if (!decision.IsAcquired)
                {
                    ValueTask rejectionSend;
                    try
                    {
                        rejectionSend = RejectAdmission(
                            connection.Session,
                            requestId,
                            decision,
                            oneWay: false,
                            callState: admittedCallState,
                            cancellationToken: connection.ConnectionToken);
                    }
                    finally
                    {
                        ReleasePendingAdmissionState(session, requestCancellationMap, requestId, admittedCallState);
                    }
                    return rejectionSend;
                }
                if (!decision.HasBoundLogicalPermit)
                    admittedCallState.AttachAdmissionLease(decision.Lease!);
                if (needsInvocationToken)
                    admittedCallState.BeginDeferredAdmissionCancellation();
            }

            if (!binding.CanPrepareDispatch())
            {
                if (admittedCallState is not null)
                    ReleasePendingAdmissionState(session, requestCancellationMap, requestId, admittedCallState);
                return session.SendRpcErrorWithBackpressureAsync(
                    requestId, PreparedBindingRetiredError(), connection.ConnectionToken);
            }

            // This applies only at the direct read-loop entry, never a queued/decode wrapper.
            handoff.MayDeferRuntimeScope = handoff.Enabled && !isCompressed &&
                admissionProgram is null && moduleCancellation.CanBeCanceled;

            // A direct grant can reuse the same request permit slot as a resumed grant.
            // The admission lease and its lifetime are independent of this slot.
            var reusePlainPermit = !isCompressed && facts.Descriptor.Kind == RpcMethodKind.Unary;
            var admission = _callAdmission.TryReserveDispatchCall(
                connection, mayDecode: isCompressed, reusePlainPermit, out var requestOwner);
            if (admission != ServerCallAdmissionResult.Acquired)
            {
                if (admittedCallState is not null)
                    ReleasePendingAdmissionState(session, requestCancellationMap, requestId, admittedCallState);
                return SendCallReservationRejectionAsync(connection, requestId, admission);
            }

            if (isCompressed && ShouldUsePersistentDecode(flags, payload))
            {
                return DispatchRpcWithPersistentDecodeAsync(
                    connection,
                    requestId,
                    flags,
                    payload,
                    request,
                    moduleCancellation,
                    facts,
                    binding,
                    requestCancellationMap,
                    serverLoopToken,
                    admittedCallState,
                    requestOwner,
                    retainedAdmissionPayload);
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
                    if (facts.Descriptor.HasClientStreams)
                        admittedCallState.SetEarlyInputStreamCount(facts.Descriptor.ClientStreamCount);
                    if (!TryPrepareCompressedRequestDecode(
                            requestOwner,
                            retainedAdmissionPayload?.RetainedPermit,
                            flags,
                            payload,
                            out var decodePermit,
                            out var resourceRejection))
                    {
                        retainedAdmissionPayload?.Dispose();
                        var rejection = resourceRejection ?? throw new InvalidOperationException(
                            "Compressed request decode resource rejection is missing its error.");
                        CompleteFailedRequestStreams(session, requestId, rejection);
                        var responseSend = session.SendRpcErrorWithBackpressureAsync(
                            requestId, rejection, connection.ConnectionToken);
                        return ReleaseDispatchResourcesAfterResponseAsync(
                            responseSend,
                            admittedCallState,
                            requestId,
                            requestCancellationMap,
                            connection,
                            requestOwner);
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
                CompleteFailedRequestStreams(session, requestId, exception);
                var responseSend = session.SendRpcErrorWithBackpressureAsync(
                    requestId, exception, connection.ConnectionToken);
                return ReleaseDispatchResourcesAfterResponseAsync(
                    responseSend,
                    admittedCallState,
                    requestId,
                    requestCancellationMap,
                    connection,
                    requestOwner);
            }
            catch (OperationCanceledException exception)
            {
                retainedAdmissionPayload?.Dispose();
                session.ReturnDecodedPayload(decodedRequestOwner);
                decodedRequestOwner = null;
                CompleteFailedRequestStreams(session, requestId, exception);
                var responseSend = session.SendRpcErrorWithBackpressureAsync(
                    requestId,
                    MapServerCancellationException(admittedCallState, request.RpcDeadline),
                    connection.ConnectionToken);
                return ReleaseDispatchResourcesAfterResponseAsync(
                    responseSend,
                    admittedCallState,
                    requestId,
                    requestCancellationMap,
                    connection,
                    requestOwner);
            }
            catch (Exception exception)
            {
                retainedAdmissionPayload?.Dispose();
                session.ReturnDecodedPayload(decodedRequestOwner);
                CompleteFailedRequestStreams(session, requestId, exception);
                ReleaseDispatchResources(
                    admittedCallState,
                    requestId,
                    requestCancellationMap,
                    connection,
                    requestOwner);
                throw;
            }

            // Reusing a slot must not opt admitted calls into response handoff.
            handoff.Enabled &= admissionProgram is null && (reusePlainPermit ||
                (!isCompressed && (flags & ProtocolV2FrameFlags.HasReturn) == 0)) &&
                !moduleCancellation.CanBeCanceled;
            return ContinueRpcDispatchCore(
                connection,
                requestId,
                flags,
                request,
                moduleCancellation,
                facts,
                binding,
                requestCancellationMap,
                serverLoopToken,
                admittedCallState,
                requestOwner,
                decodedRequestOwner,
                ref handoff);
        }
        finally
        {
            if (ownsAdmissionProgramUse)
                admissionProgram!.ReleaseUse();
        }
    }

    private static bool IsSupportedPreparedTwoWayShape(RpcMethodDescriptor method, ProtocolV2FrameFlags flags)
    {
        var hasReturn = (flags & ProtocolV2FrameFlags.HasReturn) != 0;
        return method.Kind switch
        {
            RpcMethodKind.Unary => !method.HasClientStreams && method.HasResponsePayload == hasReturn,
            RpcMethodKind.ClientStreaming => method.HasClientStreams && method.ClientStreamCount > 0 &&
                method.HasResponsePayload == hasReturn,
            RpcMethodKind.ServerStreaming => !method.HasClientStreams && !hasReturn,
            RpcMethodKind.DuplexStreaming => method.HasClientStreams && method.ClientStreamCount > 0 && !hasReturn,
            _ => false
        };
    }

    private ValueTask AwaitDispatchRpcNoReturnAsync(
        ValueTask invokeTask,
        RpcSession session,
        long requestId,
        ServerCallCancellationState callState,
        StripedLongMap<ServerCallCancellationState> requestCancellationMap,
        ServerConnectionState connection,
        SharpLinkCallContextSnapshot? callContext, SharpLinkMetadata? metadata,
        RpcMethodDescriptor method,
        CancellationToken cancellationToken,
        ServerDispatchPermit requestPermit)
        => requestPermit.HeapOwner is { } heapOwner
            ? AwaitDispatchRpcNoReturnCoreAsync(
                invokeTask, session, requestId, callState,
                requestCancellationMap, connection, callContext, metadata, method,
                cancellationToken, heapOwner)
            : AwaitDispatchRpcNoReturnCoreAsync(
                invokeTask, session, requestId, callState,
                requestCancellationMap, connection, callContext, metadata, method,
                cancellationToken, requestPermit);

    // Both concrete permit types are server-owned. The read loop, queued admission
    // and persistent decode consume the resulting receipt exactly once.
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask AwaitDispatchRpcNoReturnCoreAsync<TOwner>(
        ValueTask invokeTask,
        RpcSession session,
        long requestId,
        ServerCallCancellationState callState,
        StripedLongMap<ServerCallCancellationState> requestCancellationMap,
        ServerConnectionState connection,
        SharpLinkCallContextSnapshot? callContext, SharpLinkMetadata? metadata,
        RpcMethodDescriptor method,
        CancellationToken cancellationToken,
        TOwner requestPermit)
        where TOwner : IDispatchPermitCarrier
    {
        try
        {
            await invokeTask.ConfigureAwait(false);
            if (callContext is SharpLinkServerInvocationContext
                {
                    Status: SharpLinkInvocationStatus.Pending
                } interceptorContext)
                interceptorContext.Status = SharpLinkInvocationStatus.Succeeded;
            if (TryClaimCallCompletion(callState))
            {
                await session.SendPacketWithBackpressureAsync(
                    ProtocolV2FrameType.Response,
                    ProtocolV2FrameFlags.None,
                    requestId,
                    connection.ConnectionToken).ConfigureAwait(false);
            }
            else
            {
                await TrySendModuleDrainError(
                    callState, session, requestId, connection.ConnectionToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException exception)
        {
            CompleteFailedRequestStreams(session, requestId, exception);
            if (TryClaimCallCompletion(callState))
            {
                await session.SendRpcErrorWithBackpressureAsync(
                    requestId,
                    MapServerCancellationException(callState, callState.Deadline),
                    connection.ConnectionToken).ConfigureAwait(false);
            }
            else
            {
                await TrySendModuleDrainError(
                    callState, session, requestId, connection.ConnectionToken).ConfigureAwait(false);
            }
        }
        catch (Exception e)
        {
            CompleteFailedRequestStreams(session, requestId, e);
            if (TryClaimCallCompletion(callState))
            {
                await session.SendRpcErrorWithBackpressureAsync(
                    requestId,
                    MapServiceException(
                        e,
                        callContext ?? connection.GetCallContextSnapshot(callState.Deadline, metadata),
                        session,
                        method,
                        requestId,
                        cancellationToken),
                    connection.ConnectionToken).ConfigureAwait(false);
            }
            else
            {
                await TrySendModuleDrainError(
                    callState, session, requestId, connection.ConnectionToken).ConfigureAwait(false);
            }
        }
        finally
        {
            ReleaseDispatchResources(
                callState,
                requestId,
                requestCancellationMap,
                connection,
                requestPermit.AsDispatchPermit());
        }
    }

    private ValueTask AwaitDispatchRpcAsync(
        ValueTask invokeTask,
        RpcSession session,
        long requestId,
        IRpcByteBufferWriter writer,
        PacketToken token,
        ServerCallCancellationState callState,
        StripedLongMap<ServerCallCancellationState> requestCancellationMap,
        ServerConnectionState connection,
        SharpLinkCallContextSnapshot? callContext, SharpLinkMetadata? metadata,
        RpcMethodDescriptor method,
        CancellationToken cancellationToken,
        ServerDispatchPermit requestPermit)
        => requestPermit.HeapOwner is { } heapOwner
            ? AwaitDispatchRpcCoreAsync(
                invokeTask, session, requestId, writer,
                token, callState, requestCancellationMap, connection,
                callContext, metadata, method, cancellationToken, heapOwner)
            : AwaitDispatchRpcCoreAsync(
                invokeTask, session, requestId, writer,
                token, callState, requestCancellationMap, connection,
                callContext, metadata, method, cancellationToken, requestPermit);

    // The outer request or admission continuation consumes this source exactly once.
    // Only the two server-owned permit carrier types close the state machine.
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask AwaitDispatchRpcCoreAsync<TOwner>(
        ValueTask invokeTask,
        RpcSession session,
        long requestId,
        IRpcByteBufferWriter writer,
        PacketToken token,
        ServerCallCancellationState callState,
        StripedLongMap<ServerCallCancellationState> requestCancellationMap,
        ServerConnectionState connection,
        SharpLinkCallContextSnapshot? callContext, SharpLinkMetadata? metadata,
        RpcMethodDescriptor method,
        CancellationToken cancellationToken,
        TOwner requestPermit)
        where TOwner : IDispatchPermitCarrier
    {
        var ownsWriter = true;
        try
        {
            await invokeTask.ConfigureAwait(false);
            callState.CompleteDeferredMetrics();
            if (callContext is SharpLinkServerInvocationContext
                {
                    Status: SharpLinkInvocationStatus.Pending
                } interceptorContext)
                interceptorContext.Status = SharpLinkInvocationStatus.Succeeded;
            if (!TryClaimCallCompletion(callState))
            {
                _runtimeContext.Buffers.Return(writer);
                ownsWriter = false;
                await TrySendModuleDrainError(
                    callState, session, requestId, connection.ConnectionToken).ConfigureAwait(false);
                return;
            }
            writer.EndPacket(token);
            ownsWriter = false;
            await session
                .SendPacketWithBackpressureAsync(writer, connection.ConnectionToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException exception)
        {
            callState.CompleteDeferredMetrics(exception);
            CompleteFailedRequestStreams(session, requestId, exception);
            if (!ownsWriter)
                throw;

            _runtimeContext.Buffers.Return(writer);
            if (TryClaimCallCompletion(callState))
            {
                await session.SendRpcErrorWithBackpressureAsync(
                    requestId,
                    MapServerCancellationException(callState, callState.Deadline),
                    connection.ConnectionToken).ConfigureAwait(false);
            }
            else
            {
                await TrySendModuleDrainError(
                    callState, session, requestId, connection.ConnectionToken).ConfigureAwait(false);
            }
        }
        catch (Exception e)
        {
            callState.CompleteDeferredMetrics(e);
            CompleteFailedRequestStreams(session, requestId, e);
            if (!ownsWriter)
            {
                if (e is SharpLinkCompressionProviderException compressionException)
                {
                    await session.SendRpcErrorWithBackpressureAsync(
                        requestId,
                        compressionException,
                        connection.ConnectionToken).ConfigureAwait(false);
                    return;
                }
                throw;
            }

            _runtimeContext.Buffers.Return(writer);
            if (TryClaimCallCompletion(callState))
            {
                await session.SendRpcErrorWithBackpressureAsync(
                    requestId,
                    MapServiceException(
                        e,
                        callContext ?? connection.GetCallContextSnapshot(callState.Deadline, metadata),
                        session,
                        method,
                        requestId,
                        cancellationToken),
                    connection.ConnectionToken).ConfigureAwait(false);
            }
            else
            {
                await TrySendModuleDrainError(
                    callState, session, requestId, connection.ConnectionToken).ConfigureAwait(false);
            }
        }
        finally
        {
            ReleaseDispatchResources(
                callState,
                requestId,
                requestCancellationMap,
                connection,
                requestPermit.AsDispatchPermit());
        }
    }
}
