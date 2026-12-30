namespace SharpLink.Runtime;

internal sealed partial class RpcSession
{
    internal void SendPacket(
        IRpcByteBufferWriter packet,
        IRequestEmissionFailureObserver? failureObserver = null)
        => SendPacketCore(packet, failureObserver, default);

    internal void SendStreamControl(IRpcByteBufferWriter packet, ProtocolV2FrameType type)
        => SendPacketCore(packet, null, type);

    private void SendPacketCore(
        IRpcByteBufferWriter packet,
        IRequestEmissionFailureObserver? failureObserver,
        ProtocolV2FrameType streamControl)
    {
        packet = PrepareOutboundFrame(packet, CancellationToken.None);
        var pump = GetOrCreatePumpOrReturn(packet);
        var frame = streamControl is ProtocolV2FrameType.WindowUpdate or ProtocolV2FrameType.Cancel
            ? CreateControlFrameOrReturn(packet, streamControl, pump)
            : CreateFrameOrReturn(packet, forceFlush: false, flushCompletion: null, failureObserver);
        var result = pump.TryEnqueue(frame);
        if (result == SendEnqueueResult.Full)
        {
            throw SharpLinkResourceExhaustion.Create(
                SharpLinkResourceExhaustion.SendQueueCapacity,
                $"Session send queue exceeded its {RuntimeContext.FlowControl.MaxSendQueueBytes}-byte limit (send_queue_capacity).");
        }
        if (result == SendEnqueueResult.Closed)
            throw GetTerminalException();
    }

    private int _waitingCancels;

    // Local completion cannot wait for a socket write. Preserve the original
    // ordering fence and transfer this exact frame to the same pump on Full.
    internal Task? EnqueueCancel(long requestId, ProtocolV2CancelReason reason)
    {
        var packet = PrepareOutboundFrame(this.CreateCancelPacket(requestId, reason), CancellationToken.None);
        var pump = GetOrCreatePumpOrReturn(packet);
        var frame = CreateControlFrameOrReturn(packet, ProtocolV2FrameType.Cancel, pump);
        return pump.TryEnqueueForBackpressure(frame) switch
        {
            SendEnqueueResult.Accepted => null,
            SendEnqueueResult.Full => WaitForCancelCapacityAsync(pump, frame),
            _ => throw GetTerminalException()
        };
    }

    private async Task WaitForCancelCapacityAsync(SendPump pump, OwnedFrame frame)
    {
        // Cancelled calls release their pending slots immediately. Bound their
        // outstanding writers separately, even under continuous churn.
        var waiting = Interlocked.Increment(ref _waitingCancels);
        try
        {
            if (waiting > RuntimeContext.Protocol.MaxPendingRequestsPerConnection)
            {
                var failure = CreateSendEnqueueFailure(SendEnqueueResult.Full);
                ReturnUnpublishedFrame(frame.Owner, failure);
                Fault(failure);
                return;
            }

            CancellationTokenSource timer;
            try { timer = new CancellationTokenSource(TimeSpan.FromSeconds(30), RuntimeContext.TimeProvider); }
            catch (Exception failure)
            {
                ReturnUnpublishedFrame(frame.Owner, failure);
                throw;
            }

            // The pump owns the writer through admission or rejection. A
            // session stop independently wakes all of its capacity waiters.
            using (timer)
            {
                try
                {
                    await AwaitBackpressureEnqueueAsync(pump, frame, timer.Token, responseRequestId: 0)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException error) when (timer.IsCancellationRequested)
                {
                    // Losing a terminal on a live session strands the remote call.
                    Fault(new TimeoutException("Timed out waiting for Cancel send capacity.", error));
                }
            }
        }
        catch (SharpLinkException error) when (ReferenceEquals(error, Volatile.Read(ref _terminal)?.Exception)) { }
        catch (Exception failure)
        {
            Fault(failure);
            throw;
        }
        finally { Interlocked.Decrement(ref _waitingCancels); }
    }

    private OwnedFrame CreateControlFrameOrReturn(
        IRpcByteBufferWriter packet, ProtocolV2FrameType type, SendPump pump)
    {
        try
        {
            return type == ProtocolV2FrameType.WindowUpdate
                ? OwnedFrame.WindowUpdate(packet)
                : OwnedFrame.Cancel(packet, pump.CapturePendingWindowUpdates());
        }
        catch (Exception failure)
        {
            ReturnUnpublishedFrame(packet, failure);
            throw;
        }
    }

    /// <summary>
    /// Runs the outbound frame preparation that has to happen outside any call-level arbitration.
    /// </summary>
    /// <remarks>
    /// Compression is provided by a user extension, so it can block, advance a clock, or call back
    /// into the runtime. A caller that also has to decide between publishing a Request and honouring
    /// a terminal reason therefore cannot run this while it holds that decision's gate: the gate
    /// would be held across arbitrary extension code, and a fault raised here has to surface
    /// synchronously, before the caller decides whether the frame was published.
    /// On success the caller owns the returned packet. On failure this method has already
    /// attempted to return each writer it owned, even when a return itself failed.
    /// </remarks>
    internal IRpcByteBufferWriter PrepareOutboundFrame(
        IRpcByteBufferWriter packet,
        CancellationToken cancellationToken,
        bool allowEmpty = false)
    {
        ArgumentNullException.ThrowIfNull(packet);
        try
        {
            if (Volatile.Read(ref _terminal) is { } terminal)
                throw terminal.Exception;

            if (!allowEmpty && Volatile.Read(ref _responseMetadata) is { } responses)
                responses.Apply(packet, NegotiatedMaxFramePayloadBytes);
            if (!allowEmpty && TryCompressOutboundPacket(packet, cancellationToken) is { } compressed)
            {
                // Return can recycle the original before throwing. Transfer cleanup
                // responsibility first so a failure releases only the replacement.
                var original = packet;
                packet = compressed;
                RuntimeContext.Buffers.Return(original);
            }

            ValidateOutboundPacket(packet, allowEmpty);
            return packet;
        }
        catch (Exception failure)
        {
            ReturnUnpublishedFrame(packet, failure);
            throw;
        }
    }

    /// <summary>
    /// Attempts the synchronous half of a send: admission of one prepared frame into the send queue.
    /// </summary>
    /// <remarks>
    /// Admission and wakeup are synchronous. Pending calls use <see cref="RequestFrame"/>
    /// directly so they can release the completion gate before waking the pump.
    /// Rejection returns the packet to its pool. Only an accepted frame produces an
    /// <paramref name="emission"/> waiter.
    /// </remarks>
    /// <param name="packet">A frame that <see cref="PrepareOutboundFrame"/> already accepted.</param>
    /// <param name="observeEmission">Whether the caller needs a waiter for the transport write.</param>
    /// <param name="cancellationToken">Caller cancellation observed while waiting for emission.</param>
    /// <param name="failureObserver">Observer notified when the queued frame fails in the transport.</param>
    /// <param name="emission">
    /// The emission waiter for an accepted frame, or <c>default</c> for every other outcome.
    /// </param>
    /// <param name="rejection">
    /// Set when the frame never reached the queue. The packet has already been returned to the pool
    /// on that path, so the caller must not return it again.
    /// </param>
    /// <param name="useInputHeadReceipt">Uses the single-consumer receipt of a generated input pump.</param>
    /// <param name="directCompletion">Exclusive physical completion owner for a plain timed OneWay.
    /// The caller waits on that owner instead of the returned value.</param>
    /// <returns><c>true</c> when the frame is in the send queue.</returns>
    internal bool TryEnqueuePreparedFrame(
        IRpcByteBufferWriter packet,
        bool observeEmission,
        CancellationToken cancellationToken,
        IRequestEmissionFailureObserver? failureObserver,
        out ValueTask emission,
        out Exception? rejection,
        bool useInputHeadReceipt = false,
        IFrameFlushCompletion? directCompletion = null)
    {
        emission = default;
        RequestFrame request;
        try
        {
            request = new RequestFrame(this, packet, observeEmission, cancellationToken,
                failureObserver, useInputHeadReceipt, directCompletion);
        }
        catch (Exception failure)
        {
            rejection = failure;
            return false;
        }

        rejection = request.TryAppend(pending: false);
        if (rejection is not null)
        {
            rejection = request.ReturnRejected(rejection);
            return false;
        }
        if (observeEmission)
            emission = request.ObserveEmission(cancellationToken);
        return true;
    }

    // A send without a receipt has no pending owner or emission waiter.
    private bool TryEnqueueUnobservedFrame(IRpcByteBufferWriter packet, out Exception? rejection)
    {
        SendPump pump;
        OwnedFrame frame;
        try
        {
            pump = GetOrCreateActivePump();
            if (packet is PooledByteBufferWriter pooled)
            {
                var memory = pooled.WrittenMemory;
                frame = new OwnedFrame(pooled, memory, GetFramePriority(memory.Span));
            }
            else
            {
                frame = new OwnedFrame(packet, false, null, GetFramePriority(packet.WrittenSpan));
            }
        }
        catch (Exception failure)
        {
            rejection = ReturnRejectedWriter(packet, failure);
            return false;
        }

        // Construction can run custom code. Recheck shutdown before transferring ownership.
        if (Volatile.Read(ref _terminal) is { } terminal)
        {
            rejection = ReturnRejectedWriter(packet, terminal.Exception);
            return false;
        }
        var result = pump.TryAppend(frame, pending: false);
        if (result != SendEnqueueResult.Accepted)
        {
            rejection = ReturnRejectedWriter(packet, CreateSendEnqueueFailure(result));
            return false;
        }
        rejection = null;
        return true;
    }

    // Custom writer access and pump construction can run caller code. Capture
    // both before taking a pending call's gate, then recheck the slot there.
    // After admission, only immutable facts and the receipt remain accessible.
    internal readonly struct RequestFrame
    {
        private readonly RpcSession _session;
        private readonly SendPump _pump;
        private readonly OwnedFrame _frame;

        internal RequestFrame(RpcSession session, IRpcByteBufferWriter writer,
            bool observeEmission, CancellationToken token, IRequestEmissionFailureObserver? observer,
            bool useInputHeadReceipt, IFrameFlushCompletion? directCompletion = null)
        {
            _session = session;
            _pump = session.GetOrCreatePumpOrReturn(writer);
            var inputHead = directCompletion is null && observeEmission && useInputHeadReceipt &&
                            token.CanBeCanceled && observer is null
                ? new InputHeadEmission()
                : null;
            var completion = observeEmission && inputHead is null && directCompletion is null
                ? new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously)
                : null;
            _frame = session.CreateFrameOrReturn(writer, false, completion, observer, inputHead, directCompletion);
        }

        internal int Length => _frame.Length;

        internal void SignalAfterQueued() => _pump.SignalAfterQueued();

        internal Exception? TryAppend(bool pending)
        {
            if (Volatile.Read(ref _session._terminal) is { } terminal)
                return terminal.Exception;
            var result = _pump.TryAppend(_frame, pending);
            return result == SendEnqueueResult.Accepted ? null : _session.CreateSendEnqueueFailure(result);
        }

        internal Exception ReturnRejected(Exception rejection)
            => _session.ReturnRejectedWriter(_frame.Owner, rejection);

        internal ValueTask ObserveEmission(CancellationToken token)
        {
            if (_frame.InputHead is { } inputHead)
                return inputHead.Wait(token);
            if (_frame.FlushCompletion is not { } completion)
                return default;
            return token.CanBeCanceled ? AwaitEmissionAsync(completion, token) : new ValueTask(completion.Task);
        }
    }

    private Exception ReturnRejectedWriter(IRpcByteBufferWriter writer, Exception rejection)
    {
        try { RuntimeContext.Buffers.Return(writer); }
        catch (Exception cleanup) { return new AggregateException(rejection, cleanup); }
        return rejection;
    }

    /// <summary>Maps a rejected admission result to the failure the caller has to observe.</summary>
    internal Exception CreateSendEnqueueFailure(SendEnqueueResult result)
        => result switch
        {
            SendEnqueueResult.Full => SharpLinkResourceExhaustion.Create(
                SharpLinkResourceExhaustion.SendQueueCapacity,
                $"Session send queue exceeded its {RuntimeContext.FlowControl.MaxSendQueueBytes}-byte limit (send_queue_capacity)."),
            SendEnqueueResult.Closed => GetTerminalException(),
            _ => new InvalidOperationException(
                $"Send queue admission returned '{result}', which is not a rejection.")
        };

    private static async ValueTask AwaitEmissionAsync(
        TaskCompletionSource<bool> completion,
        CancellationToken cancellationToken)
    {
        try
        {
            await completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The pump still owns the frame and completes this waiter during teardown.
            // Task.WaitAsync does not observe a source fault that arrives after its own
            // cancellation (an already-cancelled token cancels the wait without
            // registering on the source), so observe the late fault here to keep it off
            // the finalizer (issue #216).
            ObserveAbandonedFlushCompletion(completion.Task);
            throw;
        }
    }
}
