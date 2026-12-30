namespace SharpLink.Runtime;

internal sealed partial class RpcSession
{
    internal void SendPacket(
        IRpcByteBufferWriter packet,
        IRequestEmissionFailureObserver? failureObserver = null)
    {
        packet = PrepareOutboundFrame(packet, CancellationToken.None);
        var pump = GetOrCreatePumpOrReturn(packet);
        var frame = CreateFrameOrReturn(packet, forceFlush: false, flushCompletion: null, failureObserver);
        var result = pump.TryEnqueue(frame);
        if (result != SendEnqueueResult.Accepted)
            throw CreateSendEnqueueFailure(result);
    }

    private int _waitingCancels;
    private int _waitingUpdates;
    private Task? _updateTail;

    internal void SendStreamControl(IRpcByteBufferWriter packet, ProtocolV2FrameType type)
    {
        // The receive path has no caller-owned task. Admission failure faults
        // this session and the pump joins the pending writers at shutdown.
        if (EnqueueStreamControl(packet, type) is { } admission)
            ObserveAbandonedFlushCompletion(admission);
    }

    internal Task? EnqueueCancel(long requestId, ProtocolV2CancelReason reason)
        => EnqueueStreamControl(this.CreateCancelPacket(requestId, reason), ProtocolV2FrameType.Cancel);

    private Task? EnqueueStreamControl(IRpcByteBufferWriter packet, ProtocolV2FrameType type)
    {
        packet = PrepareOutboundFrame(packet, CancellationToken.None);
        var pump = GetOrCreatePumpOrReturn(packet);
        // An older credit may still have no published sequence number. Never
        // reserve space for a shorter Cancel ahead of it, or stall the reader
        // waiting for an update that cannot yet enter the progress FIFO.
        if (type == ProtocolV2FrameType.Cancel && Volatile.Read(ref _updateTail) is { } prior)
            return WaitForControlCapacityAsync(pump, default, packet, prior, null);

        var frame = CreateControlFrameOrReturn(packet, type, pump);
        var result = pump.TryEnqueueForBackpressure(frame);
        if (result == SendEnqueueResult.Accepted)
            return null;
        if (result == SendEnqueueResult.Closed)
            throw GetTerminalException();
        if (!frame.IsWindowUpdate)
            return WaitForControlCapacityAsync(pump, frame, null, null, null);

        // Only a rejected credit needs a publication receipt. Every Cancel
        // snapshots a fixed prefix, independent of credits arriving later.
        var published = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var previous = Interlocked.Exchange(ref _updateTail, published.Task);
        return WaitForControlCapacityAsync(pump, frame, null, previous, published);
    }

    private async Task WaitForControlCapacityAsync(SendPump pump, OwnedFrame frame,
        IRpcByteBufferWriter? deferredCancel, Task? previous, TaskCompletionSource? published)
    {
        var waiting = published is null
            ? Interlocked.Increment(ref _waitingCancels)
            : Interlocked.Increment(ref _waitingUpdates);
        IRpcByteBufferWriter? owned = deferredCancel ?? frame.Owner;
        var registration = published ?? (previous is null ? null :
            new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        var registered = registration is not null && pump.TryBeginControlAdmission(registration.Task);
        SharpLinkException? publishedFailure = null;
        try
        {
            if (registration is not null && !registered)
                throw GetTerminalException();
            if (waiting > RuntimeContext.Protocol.MaxPendingRequestsPerConnection)
                throw CreateSendEnqueueFailure(SendEnqueueResult.Full);

            using var timer = new CancellationTokenSource(TimeSpan.FromSeconds(30), RuntimeContext.TimeProvider);
            try
            {
                if (previous is not null)
                    await previous.WaitAsync(timer.Token).ConfigureAwait(false);
                if (Volatile.Read(ref _terminal) is { } terminal)
                    throw terminal.Exception;
                // Capture the ordinary pump's WindowUpdate fence only after
                // publication. Both construction and admission own rejection.
                owned = null;
                if (deferredCancel is not null)
                    frame = CreateControlFrameOrReturn(deferredCancel, ProtocolV2FrameType.Cancel, pump);
                await AwaitBackpressureEnqueueAsync(pump, frame, timer.Token, responseRequestId: 0)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException error) when (timer.IsCancellationRequested)
            {
                throw new TimeoutException("Timed out waiting for stream control send capacity.", error);
            }
        }
        catch (Exception failure)
        {
            var error = owned is null ? failure : ReturnRejectedWriter(owned, failure);
            if (!ReferenceEquals(error, Volatile.Read(ref _terminal)?.Exception))
            {
                // Publish before unblocking dependent senders, but release our
                // drain registration before a disconnect callback can join it.
                var terminal = error as SharpLinkException ??
                    new SharpLinkException(SharpLinkErrorCode.ConnectionClosed, "Stream control admission failed.", error);
                if (TryPublishFault(terminal, SessionTerminalState.Faulted))
                    publishedFailure = terminal;
                if (error is not (TimeoutException or SharpLinkException { Code: SharpLinkErrorCode.ResourceExhausted }))
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
            }
        }
        finally
        {
            if (published is null)
                Interlocked.Decrement(ref _waitingCancels);
            else
            {
                Interlocked.Decrement(ref _waitingUpdates);
                _ = Interlocked.CompareExchange(ref _updateTail, null, published.Task);
            }
            registration?.TrySetResult();
            if (registered)
                pump.EndControlAdmission(registration!.Task);
            if (publishedFailure is not null)
                CompletePublishedFault(publishedFailure);
        }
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
