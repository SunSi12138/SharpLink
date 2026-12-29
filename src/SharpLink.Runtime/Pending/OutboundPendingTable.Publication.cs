namespace SharpLink.Runtime;

/// <summary>
/// Request publication for <see cref="OutboundPendingTable"/>.
/// </summary>
partial class OutboundPendingTable
{
    /// <summary>
    /// Publishes one Request frame under the owning call's completion gate.
    /// </summary>
    /// <remarks>
    /// The gate is the ordering authority between "this Request reached the session send queue" and
    /// "this call produced a terminal reason that has to tell the peer". A terminal transition that
    /// wins the race removes the slot first, so this method then refuses to publish and the caller
    /// drops the frame instead of delivering a Request after its own cancel. A publication that
    /// wins marks <see cref="PendingCall.RequestPublished"/> only for an accepted frame and before
    /// the gate is released, so a later terminal transition still emits its cancel - behind the
    /// Request, because both frames share the session's normal queue.
    /// <para>
    /// The same gate is the authority on whether this call's deadline already passed, exactly as it
    /// is for an inbound response: the deadline scheduler's callback is the wake-up, not the fact.
    /// A clock that crossed the boundary while the frame was still being prepared refuses the
    /// publication here even when the timer has not run yet, so a Request can never reach the peer
    /// carrying a budget that already elapsed on the client.
    /// </para>
    /// </remarks>
    /// <param name="writer">
    /// A frame that the caller already prepared outside this gate. It owns the packet on entry, and
    /// every path except a refused publication either queues it or returns it.
    /// </param>
    /// <param name="id">The request identifier whose pending slot gates this publication.</param>
    /// <param name="session">The session the prepared frame has to be admitted to.</param>
    /// <param name="observeEmission">Whether the caller needs a waiter for the transport write.</param>
    /// <param name="cancellationToken">Caller cancellation observed while waiting for emission.</param>
    /// <param name="failureObserver">Observer notified when the queued frame fails in the transport.</param>
    /// <param name="emission">
    /// The emission waiter for an accepted frame, or <c>default</c> for every other outcome.
    /// </param>
    /// <param name="rejection">
    /// Set when the session refused admission and already returned the frame. The caller owns the
    /// frame on every other path.
    /// </param>
    /// <param name="binding">Private N-profile route captured before building the frame, when present.</param>
    /// <param name="useInputHeadReceipt">Uses the single-consumer receipt of a generated input pump.</param>
    /// <param name="observation">Optional client interceptor observation for this physical response.</param>
    /// <returns><c>true</c> when the frame reached the send queue.</returns>
    public bool TryPublishRequest(
        long id,
        RpcSession session,
        IRpcByteBufferWriter writer,
        bool observeEmission,
        CancellationToken cancellationToken,
        IRequestEmissionFailureObserver? failureObserver,
        out ValueTask emission,
        out Exception? rejection,
        PreparedContractRoute? binding = null,
        bool useInputHeadReceipt = false,
        SharpLinkInvocationObservation? observation = null)
    {
        emission = default;
        rejection = null;
        ref var slot = ref ReadSlot(id);
        var current = Volatile.Read(ref slot);
        if (current is null || current.Id != id)
            return false;

        RpcSession.RequestFrame request;
        PendingCall? expiredCall = null;
        while (true)
        {
            try
            {
                request = new RpcSession.RequestFrame(session, writer, observeEmission, cancellationToken,
                    failureObserver, useInputHeadReceipt);
            }
            catch (Exception failure)
            {
                rejection = failure;
                return false;
            }

            lock (current.CompletionGate)
            {
                if (!ReferenceEquals(Volatile.Read(ref slot), current) || current.Id != id)
                    return false;

                if (!TrySampleDeadline(ref slot, current, id, out var expired))
                    return false;
                if (expired)
                {
                    // Sample the deadline at admission even if its timer has not fired.
                    if (!ReferenceEquals(Interlocked.CompareExchange(ref slot, null, current), current))
                        return false;
                    expiredCall = current;
                    break;
                }
                if (binding is null || binding.TryEnter(session))
                {
                    // No writer access, callbacks or receipt registration under the gate.
                    try { rejection = request.TryAppend(pending: true); }
                    finally { binding?.Leave(); }
                    if (rejection is null)
                    {
                        // Clear previous retry metadata before exposing the new attempt.
                        observation?.RecordHeaders(null);
                        current.Observation = binding?.Sampler is { } sampler &&
                            current.Kind != PendingCallKind.OneWayClientStreaming
                            ? sampler.Start(id, observation) : observation;
                        current.MarkRequestPublished();
                    }
                    break;
                }
            }

            // No append was attempted. Custom writers can reenter, so patch and
            // recapture the frame outside the gate, then recheck slot and deadline.
            if (!session.TryRetargetUnpublishedRequest(binding, writer, cancellationToken, default,
                    out binding, out rejection))
                return false;
        }

        if (rejection is not null)
        {
            rejection = request.ReturnRejected(rejection);
            return false;
        }

        if (expiredCall is null)
        {
            // Waking a timed batch can synchronously dispose a custom timer.
            // Like a meter listener, it can cancel and reuse this PendingCall.
            // Signal before registering a receipt or notifying any listeners.
            request.SignalAfterQueued();
            if (observeEmission)
                emission = request.ObserveEmission(cancellationToken);
            SharpLinkTelemetry.AddSendQueueBytes(request.Length);
            return true;
        }

        var emptyPayload = ReadOnlySequence<byte>.Empty;
        CompleteTakenCall(
            expiredCall,
            PendingCallCompletionReason.DeadlineExceeded,
            exception: null,
            ref emptyPayload);
        return false;
    }
}
