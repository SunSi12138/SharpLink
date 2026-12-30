namespace SharpLink.Runtime;

internal sealed partial class RpcSession
{
    private sealed partial class SendPump
    {
        // Immutable marker: it never owns nodes or a session. Its publication
        // makes a concurrent release/stop join the gate before the final recheck,
        // without allocating a queue for an operation that recovers immediately.
        private static readonly PendingEnqueueQueue RegistrationInProgress = new(Task.CompletedTask);

        private ValueTask<SendEnqueueResult> FailUnreservedEnqueue(OwnedFrame frame, Exception failure)
        {
            try { ReturnUnreserved(frame); }
            catch (Exception cleanup) { failure = new AggregateException(failure, cleanup); }
            return ValueTask.FromException<SendEnqueueResult>(failure);
        }

        // Preserve the ordinary rejection result when cleanup succeeds. Only a
        // throwing return needs the admission failure materialized here.
        private void ReturnRejectedFrame(OwnedFrame frame, SendEnqueueResult result, bool reserved)
        {
            try
            {
                if (reserved)
                    CompleteReserved(frame, exception: null, completeFlushWaiter: false);
                else
                    ReturnUnreserved(frame);
            }
            catch (Exception cleanup)
            {
                // Use the same published terminal instance as the caller would
                // observe from a plain Closed result.
                throw new AggregateException(_session.CreateSendEnqueueFailure(result), cleanup);
            }
        }

        // Replaces the broadcast capacity signal with the pending operation's
        // own frame and completion. No second maintenance census is maintained.
        private ValueTask<SendEnqueueResult> EnqueueWhenFull(
            OwnedFrame frame,
            CancellationToken cancellationToken,
            bool forwarded)
        {
            Exception? failure = null;
            lock (_admissionGate)
            {
                var queue = _pumpLifetime as PendingEnqueueQueue;
                // A full queue can fail the final reserve with a load alone.
                // Order the marker store before that load and the stop recheck,
                // paired with the pump's interlocked release before its pulse.
                Interlocked.Exchange(ref _capacityChanged, queue ?? RegistrationInProgress);
                if (cancellationToken.IsCancellationRequested)
                    failure = new OperationCanceledException(cancellationToken);
                else if (RejectingCapacity)
                    failure = _session.GetTerminalException();
                else if ((frame.Priority == RpcFramePriority.UnaryResponse && DeferReply(frame.Length)) ||
                    !TryReserve(frame.Length, frame.Priority, deferQueueMeasurement: true))
                {
                    if (queue is null)
                    {
                        queue = new PendingEnqueueQueue((Task)_pumpLifetime);
                        Volatile.Write(ref _pumpLifetime, queue);
                        _capacityChanged = queue;
                    }
                    var pending = new PendingEnqueue(this, queue, frame, cancellationToken);
                    queue.Add(pending);
                    // A small-queue oversized frame still requires an empty queue.
                    if (forwarded && frame.Length <= _normalQueueLimit &&
                        frame.Priority is RpcFramePriority.Request or RpcFramePriority.BulkStream)
                        Volatile.Write(ref queue.ForwardedNormal, pending);
                    pending.RegisterCancellation();
                    return new ValueTask<SendEnqueueResult>(pending.Task);
                }
                _capacityChanged = queue?.LastWaiting is null ? null : queue;
            }

            if (failure is not null)
                return FailUnreservedEnqueue(frame, failure);
            SharpLinkTelemetry.AddSendQueueBytes(frame.Length);
            if (!RejectingCapacity &&
                TryPublishFrame(frame))
            {
                _wakeup.SignalAfterQueued();
                return ValueTask.FromResult(SendEnqueueResult.Accepted);
            }
            ReturnRejectedFrame(frame, SendEnqueueResult.Closed, reserved: true);
            return ValueTask.FromResult(SendEnqueueResult.Closed);
        }

        // A read fault publishes its terminal before cancellation. Callbacks
        // may need the waiting writers back before the pump can stop.
        private bool RejectingCapacity
            => Volatile.Read(ref _stopped) != 0 || Volatile.Read(ref _session._terminal) is not null;

        internal void PulseCapacityWaiters()
        {
            if (Volatile.Read(ref _capacityChanged) is null)
                return;
            ResumePendingEnqueues();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void ResumePendingEnqueues(int replyCredit = 0)
        {
            PendingEnqueue? measured = null;
            while (true)
            {
                PendingEnqueue? ready = null;
                var bytes = 0;
                lock (_admissionGate)
                {
                    // A terminal pulse can retire this reservation while its
                    // synchronous metric listener joins the entire drain.
                    if (measured is { Completing: true })
                        return;
                    var queue = _capacityChanged;
                    var pending = measured ?? queue?.Head;
                    while (pending is not null && !pending.Completing)
                    {
                        if (RejectingCapacity)
                        {
                            pending.Failure = _session.GetTerminalException();
                        }
                        else if (pending.Reserved)
                        {
                            // Only the original pulse may publish this frame.
                            // It will also process the live successors in order.
                            if (!ReferenceEquals(pending, measured))
                                break;
                            var frame = pending.Frame;
                            if (TryPublishFrame(frame))
                            {
                                pending.Accepted = true;
                                pending.Frame = default;
                            }
                        }
                        else if (pending.CancellationToken.IsCancellationRequested)
                        {
                            pending.Failure = new OperationCanceledException(pending.CancellationToken);
                        }
                        else
                        {
                            var frame = pending.Frame;
                            var limit = QueueLimit(frame.Priority);
                            if (replyCredit > 0 && ReferenceEquals(queue!.ForwardedNormal, pending))
                                limit += replyCredit;
                            if ((frame.Priority == RpcFramePriority.UnaryResponse && DeferReply(frame.Length)) ||
                                !TryReserveWithin(frame.Length, limit, deferQueueMeasurement: true))
                            {
                                pending = pending.Next;
                                continue;
                            }
                            // Cancellation loses to a granted reservation, but
                            // Stop can still reject it until FIFO publication.
                            pending.Reserved = true;
                            measured = pending;
                            bytes = frame.Length;
                            break;
                        }
                        var next = pending.Next;
                        queue!.Retire(pending);
                        pending.ReadyNext = ready;
                        ready = pending;
                        measured = null;
                        pending = next;
                    }
                    _capacityChanged = queue?.LastWaiting is null ? null : queue;
                }

                // Publish earlier completions before invoking another listener.
                // A nested disconnect must be able to join those producers too.
                DispatchReadyEnqueues(ready);
                if (measured is null)
                    return;
                SharpLinkTelemetry.AddSendQueueBytes(bytes);
                measured.RecordReservationOrRelease(bytes);
            }
        }

        private void DispatchReadyEnqueues(PendingEnqueue? ready)
        {
            while (ready is not null)
            {
                var pending = ready;
                ready = pending.ReadyNext;
                pending.ReadyNext = null;
                // Buffer return and cancellation deregistration can execute or
                // join external cleanup. Never do either under the queue gate.
                if (pending.Accepted)
                {
                    CompletePendingEnqueue(pending);
                    _wakeup.SignalAfterQueued();
                }
                else
                {
                    ThreadPool.UnsafeQueueUserWorkItem(pending, preferLocal: false);
                }
            }
        }

        private void CancelPendingEnqueue(PendingEnqueue pending)
        {
            lock (_admissionGate)
            {
                if (pending.Completing || pending.Reserved || !pending.CancellationRegistered)
                    return;
                pending.Failure = new OperationCanceledException(pending.CancellationToken);
                pending.Queue.Retire(pending);
                if (pending.Queue.LastWaiting is null)
                    _capacityChanged = null;
            }
            ThreadPool.UnsafeQueueUserWorkItem(pending, preferLocal: false);
        }

        private void CompletePendingEnqueue(PendingEnqueue pending)
        {
            Exception? cleanupFailure = null;
            try
            {
                pending.CancellationRegistration.Dispose();
            }
            catch (Exception exception)
            {
                cleanupFailure = exception;
            }
            try
            {
                if (!pending.Accepted)
                {
                    if (pending.Reserved)
                        CompleteReserved(pending.Frame, exception: null, completeFlushWaiter: false, reservation: pending);
                    else
                        ReturnUnreserved(pending.Frame);
                }
            }
            catch (Exception exception)
            {
                cleanupFailure = CombineCleanupExceptions(cleanupFailure, exception);
            }
            finally
            {
                pending.Frame = default;
                lock (_admissionGate)
                {
                    pending.Queue.Remove(pending);
                    if (pending.Queue.Head is null)
                        Volatile.Write(ref _pumpLifetime, pending.Queue.PumpTask);
                }
            }
            var failure = pending.Failure;
            if (cleanupFailure is not null)
            {
                // A lost channel write reports Closed through the result, so it
                // has no stored exception. An accepted frame has no rejection.
                pending.TrySetException(pending.Accepted
                    ? cleanupFailure
                    : new AggregateException(failure ?? _session.GetTerminalException(), cleanupFailure));
            }
            else if (failure is OperationCanceledException && pending.CancellationToken.IsCancellationRequested)
                pending.TrySetCanceled(pending.CancellationToken);
            else if (failure is not null)
                pending.TrySetException(failure);
            else
                pending.TrySetResult(pending.Accepted ? SendEnqueueResult.Accepted : SendEnqueueResult.Closed);
        }

        // A delayed credit and the Cancels behind it can own writers and
        // timers before capacity registration. Join their exact snapshot too.
        private HashSet<Task>? _creditAdmissions;

        internal bool TryBeginControlAdmission(Task admission)
        {
            lock (_admissionGate)
            {
                if (RejectingCapacity)
                    return false;
                (_creditAdmissions ??= []).Add(admission);
                return true;
            }
        }

        internal void EndControlAdmission(Task admission)
        {
            lock (_admissionGate)
            {
                if (_creditAdmissions!.Remove(admission) && _creditAdmissions.Count == 0)
                    _creditAdmissions = null;
            }
        }

        internal Task CaptureBackpressuredSendDrain()
        {
            lock (_admissionGate)
            {
                var queue = _pumpLifetime as PendingEnqueueQueue;
                if (queue is null && _creditAdmissions is null)
                    return Task.CompletedTask;
                var completions = new List<Task>();
                if (_creditAdmissions is not null)
                    completions.AddRange(_creditAdmissions);
                for (var pending = queue?.Head; pending is not null; pending = pending.Next)
                    completions.Add(pending.Task);
                return ObserveEnqueueCompletionAsync(Task.WhenAll(completions));
            }
        }

        private static async Task ObserveEnqueueCompletionAsync(Task completion)
        {
            try
            {
                await completion.ConfigureAwait(false);
            }
            catch
            {
                // This cold join certifies physical transfer/cleanup, not send
                // success. Send callers still observe the original failures.
            }
        }

        private sealed class PendingEnqueueQueue(Task pumpTask)
        {
            internal readonly Task PumpTask = pumpTask;
            internal PendingEnqueue? Head;
            internal PendingEnqueue? LastWaiting;
            // One normal slot on the logical pump can await this physical queue.
            internal PendingEnqueue? ForwardedNormal;
            private PendingEnqueue? _tail;

            // One ownership list: waiting prefix, retiring suffix. The same
            // links cover physical cleanup without making future capacity
            // pulses traverse writers whose external return is still blocked.
            internal void Add(PendingEnqueue pending)
            {
                System.Diagnostics.Debug.Assert(!ReferenceEquals(this, RegistrationInProgress));
                pending.Previous = LastWaiting;
                pending.Next = LastWaiting is null ? Head : LastWaiting.Next;
                if (pending.Previous is null)
                    Head = pending;
                else
                    pending.Previous.Next = pending;
                if (pending.Next is null)
                    _tail = pending;
                else
                    pending.Next.Previous = pending;
                LastWaiting = pending;
            }

            internal void Retire(PendingEnqueue pending)
            {
                pending.Completing = true;
                if (ReferenceEquals(ForwardedNormal, pending))
                {
                    pending.RecheckReplies = pending.Failure is OperationCanceledException;
                    Volatile.Write(ref ForwardedNormal, null);
                }
                if (ReferenceEquals(LastWaiting, pending))
                    LastWaiting = pending.Previous;
                if (ReferenceEquals(_tail, pending))
                    return;
                Remove(pending);
                pending.Previous = _tail;
                _tail!.Next = pending;
                _tail = pending;
            }

            internal void Remove(PendingEnqueue pending)
            {
                if (pending.Previous is null)
                    Head = pending.Next;
                else
                    pending.Previous.Next = pending.Next;
                if (pending.Next is null)
                    _tail = pending.Previous;
                else
                    pending.Next.Previous = pending.Previous;
                pending.Previous = null;
                pending.Next = null;
            }
        }

        private sealed class PendingEnqueue(
            SendPump pump,
            PendingEnqueueQueue queue,
            OwnedFrame frame,
            CancellationToken cancellationToken) : TaskCompletionSource<SendEnqueueResult>(
                TaskCreationOptions.RunContinuationsAsynchronously), IThreadPoolWorkItem
        {
            internal readonly PendingEnqueueQueue Queue = queue;
            internal readonly CancellationToken CancellationToken = cancellationToken;
            internal readonly int Length = frame.Length;
            internal OwnedFrame Frame = frame;
            internal PendingEnqueue? Previous;
            internal PendingEnqueue? Next;
            internal PendingEnqueue? ReadyNext;
            internal bool Completing;
            internal bool Reserved;
            internal bool Accepted;
            internal bool CancellationRegistered;
            internal bool RecheckReplies;
            internal Exception? Failure;
            internal CancellationTokenRegistration CancellationRegistration;

            // Only rejected reservations can release their bytes concurrently
            // with reporting the positive delta. Whichever path finishes last
            // reports the negative delta, without delaying physical cleanup.
            private int _reservationOrRelease;

            internal void RecordReservationOrRelease(int bytes)
            {
                if (Interlocked.Exchange(ref _reservationOrRelease, 1) != 0)
                    SharpLinkTelemetry.AddSendQueueBytes(-bytes);
            }

            internal void RegisterCancellation()
            {
                CancellationRegistration = CancellationToken.UnsafeRegister(
                    static state =>
                    {
                        var pending = (PendingEnqueue)state!;
                        pending.Cancel();
                    }, this);
                // An already-cancelled token invokes the callback inline before
                // registration assignment. Publish it first, then replay that
                // cancellation while the existing admission gate is still held.
                CancellationRegistered = true;
                if (CancellationToken.IsCancellationRequested)
                    Cancel();
            }

            private void Cancel() => pump.CancelPendingEnqueue(this);

            public void Execute()
            {
                // The registration callback may run inline under the admission
                // gate. Recheck newly eligible replies only on the cleanup worker.
                pump.CompletePendingEnqueue(this);
                if (RecheckReplies)
                    pump.PulseCapacityWaiters();
            }
        }
    }
}
