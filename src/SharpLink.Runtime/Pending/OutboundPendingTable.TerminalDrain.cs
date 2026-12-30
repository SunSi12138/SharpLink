namespace SharpLink.Runtime;

internal sealed partial class OutboundPendingTable
{
    private bool TryTakeMatchingCall(
        long id,
        PendingCallCompletionReason reason,
        out PendingCall? call,
        out bool deadlineExpired)
    {
        ref var slot = ref ReadSlot(id);
        while (true)
        {
            var current = Volatile.Read(ref slot);
            if (current is null || current.Id != id)
            {
                call = null;
                deadlineExpired = false;
                return false;
            }

            lock (current.CompletionGate)
            {
                if (!ReferenceEquals(Volatile.Read(ref slot), current) || current.Id != id)
                    continue;

                // Decompression runs before TryAcceptStreamData. Apply the same shape
                // check under this gate without sampling the deadline a second time.
                if (reason == PendingCallCompletionReason.StreamDecodeFailure &&
                    current.Kind is not (PendingCallKind.ServerStreaming or PendingCallKind.DuplexStreaming))
                {
                    call = null;
                    deadlineExpired = false;
                    return false;
                }

                // Sample the authoritative monotonic boundary while owning the same
                // completion gate that claims/removes the terminal slot. A response that
                // wins before the boundary remains a response even if completion work is
                // descheduled until after the boundary; a response claiming after it loses.
                if (!TrySampleDeadline(ref slot, current, id, out deadlineExpired))
                    continue;

                // A missing slot alone cannot tell a disposing reader whether the
                // request was published or a local terminal already owes a Cancel.
                // All removers hold this gate. Grant the remote-winner fallback
                // before removal, after the last reentrant clock sample.
                if (current.Dispatcher is IStreamLocalAbortDispatcher stream && current.RequestPublished &&
                    !deadlineExpired && reason is PendingCallCompletionReason.RemoteStreamComplete or
                        PendingCallCompletionReason.RemoteError)
                    stream.AllowLateAbandonment(current.DispatcherGeneration);

                var exchanged = Interlocked.CompareExchange(ref slot, null, current);
                if (!ReferenceEquals(exchanged, current))
                    continue;

                call = current;
                return true;
            }
        }
    }

    private void CompleteTakenCall(
        PendingCall call,
        PendingCallCompletionReason reason,
        Exception? exception,
        ref ReadOnlySequence<byte> payload,
        IBuiltinWireRetryObserver? retry = null)
    {
        List<Exception>? failures = null;
        DrainTakenCall(call, reason, exception, ref payload, ref failures, retry);
        ThrowTerminalCleanupFailures(failures);
    }

    private static Exception? CreateCompletionException(
        PendingCall call,
        PendingCallCompletionReason reason)
        => reason switch
        {
            PendingCallCompletionReason.UserCancellation => call.CancellationToken.CanBeCanceled
                ? new OperationCanceledException(call.CancellationToken)
                : new OperationCanceledException(),
            PendingCallCompletionReason.DeadlineExceeded => new SharpLinkException(
                SharpLinkErrorCode.DeadlineExceeded,
                "Request deadline exceeded."),
            PendingCallCompletionReason.ConsumerAbandoned => new OperationCanceledException(
                "The response stream consumer stopped before remote completion."),
            PendingCallCompletionReason.ConnectionClosed => new SharpLinkException(
                SharpLinkErrorCode.ConnectionClosed,
                "The owning RPC connection closed."),
            _ => null
        };

    private void AbortRegistration(long id, Exception failure)
    {
        // The provider itself may be failing. Claim only the original request, without
        // consulting that provider again or touching a reentrant replacement.
        ref var slot = ref ReadSlot(id);
        var call = Volatile.Read(ref slot);
        if (call is null || call.Id != id)
            return;
        lock (call.CompletionGate)
        {
            if (!ReferenceEquals(Volatile.Read(ref slot), call) || call.Id != id ||
                !ReferenceEquals(Interlocked.CompareExchange(ref slot, null, call), call))
                return;
        }

        List<Exception>? failures = null;
        CompleteTransportFailureCall(call, PendingCallCompletionReason.SendFailure, failure, ref failures);
        ReportSecondaryFailures(failures);
    }

    // A named writer joins all inputs. A failed input must stop its siblings before
    // that join can finish. OneWay still sends its wire tails on physical writer exit.
    // For a two-way call claim the pending entry before publishing any error tail.
    // Only the winning producer carries its stream ID to the cancellation owner.
    internal async ValueTask<bool> TryCompletePublishedInputFailureAsync(long id, Exception exception, ushort? failedInput)
    {
        List<Exception>? failures = null;
        if (!TryTakeTransportFailure(ref ReadSlot(id), id, out var call, out var expired, ref failures,
                oneWayInput: failedInput is null))
            return false;
        var callbacks = CompleteTransportFailureCall(call!,
            expired ? PendingCallCompletionReason.DeadlineExceeded : PendingCallCompletionReason.SendFailure,
            expired ? null : exception, ref failures, expired ? null : failedInput);
        ReportSecondaryFailures(failures);
        if (callbacks is not null)
            await callbacks.ConfigureAwait(false);
        return true;
    }

    private void ReportSecondaryFailures(List<Exception>? failures)
    {
        if (failures is null)
            return;
        foreach (var cleanup in failures)
        {
            try { _owner.OnDeadlineCompletionFailed(cleanup); }
            catch { /* Preserve the original registration or producer failure. */ }
        }
    }

    private void CompleteTransportFailure(long id, PendingCallCompletionReason reason, Exception? exception)
    {
        List<Exception>? failures = null;
        if (!TryTakeTransportFailure(ref ReadSlot(id), id, out var call, out var expired, ref failures))
            return;
        if (expired)
        {
            reason = PendingCallCompletionReason.DeadlineExceeded;
            exception = null;
        }
        CompleteTransportFailureCall(call!, reason, exception, ref failures);
        ThrowTerminalCleanupFailures(failures);
    }

    // Send and transport failures use this fallback. Normal response/cancel/deadline races
    // retain their authoritative clock sample before entering the shared drain.
    private bool TryTakeTransportFailure(ref PendingCall? slot, long? expectedId, out PendingCall? call,
        out bool deadlineExpired, ref List<Exception>? failures, GoAwayBound? bound = null, bool? oneWayInput = null)
    {
        while (true)
        {
            var current = Volatile.Read(ref slot);
            if (current is null || expectedId is { } id && current.Id != id)
                break;
            lock (current.CompletionGate)
            {
                if (!ReferenceEquals(Volatile.Read(ref slot), current) ||
                    expectedId is { } requestId && current.Id != requestId)
                    continue;

                if (oneWayInput is { } oneWay && (!current.RequestPublished ||
                    (oneWay ? current.Kind != PendingCallKind.OneWayClientStreaming ||
                              current.InputProducer is not { HasOneWaySiblings: true }
                            : current.Kind is not (PendingCallKind.ClientStreaming or PendingCallKind.DuplexStreaming))))
                    break;

                // Inspect the complete ID under the terminal gate. Health checks
                // have their own frame type and do not contribute to this bound.
                if (bound is not null && (current.Kind == PendingCallKind.Health ||
                    unchecked((ulong)current.Id) <= bound.LastAccepted))
                    break;
                Exception? clockFailure = null;
                deadlineExpired = false;
                var sampledId = current.Id;
                try
                {
                    if (!TrySampleDeadline(ref slot, current, sampledId, out deadlineExpired))
                        continue;
                }
                catch (Exception exception)
                {
                    if (!ReferenceEquals(Volatile.Read(ref slot), current) || current.Id != sampledId)
                        continue;
                    clockFailure = exception;
                }
                if (!ReferenceEquals(Interlocked.CompareExchange(ref slot, null, current), current))
                    continue;
                call = current;
                if (clockFailure is not null) (failures ??= []).Add(clockFailure);
                // Unknown expiry is not evidence of a timeout. Keep the caller's transport
                // terminal reason and expose the clock fault separately from joined cleanup.
                return true;
            }
        }
        call = null;
        deadlineExpired = false;
        return false;
    }

    private Task? CompleteTransportFailureCall(PendingCall call, PendingCallCompletionReason reason,
        Exception? exception, ref List<Exception>? failures, ushort? failedInput = null)
    {
        var emptyPayload = ReadOnlySequence<byte>.Empty;
        return DrainTakenCall(call, reason, exception, ref emptyPayload, ref failures, failedInput: failedInput);
    }

    // Only a failed input can return a callback task. Its own writer joins that
    // task after the remote terminal has been started, outside the slot lifetime.
    private Task? DrainTakenCall(PendingCall call, PendingCallCompletionReason reason, Exception? exception,
        ref ReadOnlySequence<byte> payload, ref List<Exception>? failures, IBuiltinWireRetryObserver? retry = null,
        ushort? failedInput = null)
    {
        // Once the slot is claimed, no other terminal path can rescue it.
        // Wait outside the completion gate and defer interruptions until the
        // result, observer, page and capacity have all been returned.
        if (!call.IsRegistered)
            call.WaitForRegistration(ref failures);
        // Every terminal winner has already cleared the slot. Release its
        // storage before callbacks can reenter, independently of capacity.
        if (call.PageIndex >= 0)
            ReleaseCallPage(call.PageIndex, ref failures);
        var reusable = call.DisposeCancellationRegistration(ref failures);
        var localAbort = StreamLocalAbortResult.None;
        // A producer's cancellation callback can dispose its own response reader.
        // Claim the duplex terminal and its dispatch retention before that callback
        // can report abandonment. The owner still drains and sends Cancel afterwards.
        if (call.Kind == PendingCallKind.DuplexStreaming &&
            PendingCallCompletion.RequiresStreamAbort(reason, call.RequestPublished, call.Kind) &&
            call.Dispatcher is IStreamLocalAbortDispatcher dispatcher)
        {
            exception ??= CreateCompletionException(call, reason);
            try { localAbort = _owner.OnDuplexLocalAbort(dispatcher, call.DispatcherGeneration, exception); }
            catch (Exception failure) { (failures ??= []).Add(failure); }
        }
        // Reading Exception.Message can resume another input. Mark the shared
        // token cancelled before encoding an error or waking a consumer.
        Task? callbacks = null;
        try { callbacks = call.CancelProducer(reason, _owner, failedInput.HasValue); }
        catch (Exception failure) { (failures ??= []).Add(failure); }
        if (failedInput.HasValue)
        {
            var failureNotice = new PendingCallCompletion(call.Id, call.Kind, reason,
                call.Dispatcher, exception, call.RequestPublished, failedInput);
            NotifyCompletionOwner(in failureNotice, call.DispatcherGeneration, localAbort, ref failures);
        }

        // Decode before reporting the attempt so a malformed response is never reported as a success.
        var publishResponse = reason is
            PendingCallCompletionReason.Response or PendingCallCompletionReason.LocalStreamComplete;
        if (publishResponse && call.Operation is { } responseOperation)
        {
            exception = responseOperation.TryDeserializeResponse(ref payload);
            if (exception is not null)
                reason = PendingCallCompletionReason.RemoteError;
        }
        exception ??= CreateCompletionException(call, reason);
        // Record a physical attempt before retry or inline user continuations
        // can make the next selection. Local cancellation is not a remote error.
        if (call.Observation is CanarySampler.Sample sample)
        {
            call.Observation = null;
            sample.Finish(reason, exception);
        }
        var completion = new PendingCallCompletion(call.Id, call.Kind, reason, call.Dispatcher, exception, call.RequestPublished, failedInput);
        // AttemptOutcomeState can fail while sampling elapsed time before its policy catch.
        // An observer owns diagnostics, not permission to strand an already-removed operation.
        try { call.CompletionObserver?.OnPendingCallCompleted(in completion); }
        catch (Exception failure) { (failures ??= []).Add(failure); }

        if (retry is not null)
        {
            // Admission observes the wire error. Only a reported retry wakes the loop with a default result.
            try
            {
                retry.MarkReportedWireRetry();
                publishResponse = true;
                exception = null;
            }
            catch (Exception failure)
            {
                (failures ??= []).Add(failure);
                exception ??= failure;
            }
        }

        // Post can run the consumer inline and then throw. Never retry publication or touch the
        // operation again, but still notify the connection (including any Cancel owed to the peer).
        try
        {
            if (publishResponse)
                call.Operation?.CompleteResponse(exception);
            else
                call.Operation?.SetError(exception ?? new SharpLinkException(SharpLinkErrorCode.Internal,
                    "A pending request completed without a result."));
        }
        catch (Exception failure) { (failures ??= []).Add(failure); }
        if (!failedInput.HasValue)
            NotifyCompletionOwner(in completion, call.DispatcherGeneration, localAbort, ref failures);
        try { call.ReturnCompleted(reusable); }
        catch (Exception failure) { (failures ??= []).Add(failure); }
        try { ReleaseSlot(); }
        catch (Exception failure) { (failures ??= []).Add(failure); }
        return callbacks;
    }

    private void NotifyCompletionOwner(in PendingCallCompletion completion, long generation,
        StreamLocalAbortResult localAbort, ref List<Exception>? failures)
    {
        try
        {
            // Only a response-stream owner uses the physical rental and drain decision.
            // Keep those details out of ordinary completions and attempt observers.
            if (completion.Kind is PendingCallKind.ServerStreaming or PendingCallKind.DuplexStreaming)
                _owner.OnResponseStreamCompleted(in completion, generation, localAbort);
            else
                _owner.OnPendingCallCompleted(in completion);
        }
        catch (Exception failure) { (failures ??= []).Add(failure); }
    }

    private static void ThrowTerminalCleanupFailures(List<Exception>? failures)
    {
        if (failures is { Count: 1 })
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failures[0]).Throw();
        if (failures is not null)
            throw new AggregateException(failures);
    }
}
