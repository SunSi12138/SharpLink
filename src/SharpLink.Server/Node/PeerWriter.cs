using System.Buffers.Binary;
using System.IO;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;

namespace SharpLink;

internal interface IRequestSubmission
{
    // A budget can withdraw its queued request before the cancellation
    // signal reaches the physical call's token.
    bool Withdrawn => false;
    // Before submission, the writer still owns the physical receipt.
    void TightenDeadline(ref RpcDeadline deadline) { }
    bool TrySubmit();
    // Must only signal an asynchronous waiter. Can run during writer teardown.
    void WriteFailed(Exception error);
}

// An accepted frame has exactly one physical outcome. A writer may
// signal during teardown under its gate. Never run user work on that stack.
internal interface IWriteCompletion
{
    void Flushed(Exception? error);
}

// All producers await physical flush. A dependent Cancel or End can never
// overtake the request or item that precedes it, even across different lanes.
internal sealed class PeerWriter(PipeWriter output, NodeLimits limits, int maxPayload, TimeProvider? clock = null)
{
    // Coalesce only ready frames. Never wait for a batch to fill, or place a
    // large frame behind submitted work in the same physical flush.
    private const int BatchFrames = 16;
    private const int BatchBytes = 4096;
    // Only outgoing calls need a request receipt. Keep it on their
    // existing logical result source, outside the reusable queue entry.
    internal sealed class RequestCompletion<T>() :
        TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously), IWriteCompletion
    {
        private RequestReceipt _receipt;
        internal Task RequestFlush => _receipt.RequestFlush;
        internal bool FlushedSuccessfully => _receipt.FlushedSuccessfully;
        void IWriteCompletion.Flushed(Exception? error) => _receipt.Flushed(error);
    }

    // Embed this field in the attempt that owns the receipt. Always access
    // it in place, since the writer and the observer race on the same word.
    internal struct RequestReceipt
    {
        // Only the writer publishes a physical outcome. A waiter racing a
        // successful write either installs its own asynchronous source or
        // sees the immutable completed receipt. Failure and withdrawal always
        // get a private receipt, independent of the logical result.
        private static readonly TaskCompletionSource Written = CreateWritten();

        private static TaskCompletionSource CreateWritten()
        {
            var source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            source.SetResult();
            return source;
        }

        private TaskCompletionSource? _requestFlush;
        private TaskCompletionSource GetSource()
        {
            if (Volatile.Read(ref _requestFlush) is { } existing) return existing;
            var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return Interlocked.CompareExchange(ref _requestFlush, pending, null) ?? pending;
        }

        internal Task RequestFlush => GetSource().Task;
        internal bool FlushedSuccessfully => Volatile.Read(ref _requestFlush)?.Task.IsCompletedSuccessfully == true;

        internal void Flushed(Exception? error)
        {
            if (error == null)
                Interlocked.CompareExchange(ref _requestFlush, Written, null)?.TrySetResult();
            else if (error is OperationCanceledException cancelled)
                GetSource().TrySetCanceled(cancelled.CancellationToken);
            else GetSource().TrySetException(error);
        }
    }

    // A stream producer can be suspended between two items. Keep its hold
    // until it stops enqueueing, plus one for every accepted physical write.
    // The producer or deadline owner closes the hold once. Both can
    // observe the same receipt before publishing a terminal frame.
    internal sealed class ItemWindow() : TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
    {
        private int _remaining = 1;
        private Exception? _failure;

        internal void AddItem() => Interlocked.Increment(ref _remaining);

        internal void Release(Exception? error = null)
        {
            if (error != null) Interlocked.CompareExchange(ref _failure, error, null);
            if (Interlocked.Decrement(ref _remaining) != 0) return;
            if (_failure == null) TrySetResult();
            else if (_failure is OperationCanceledException cancelled) TrySetCanceled(cancelled.CancellationToken);
            else TrySetException(_failure);
        }

        internal Task Finish()
        {
            Release();
            return Task;
        }
    }

    // Pending progress messages carry a recipe and no encoded output. Only
    // the single writer invokes it, outside the lock, after reserving Size.
    private sealed class Deferred(int size, Func<byte[]> encode)
        : TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
    {
        internal readonly int Size = size;
        internal readonly Func<byte[]> Encode = encode;
    }

    private sealed class Work
    {
        internal PeerFrame Frame;
        internal TaskCompletionSource? Completion;
        internal IWriteCompletion? Direct;
        internal long Started;
        internal CancellationToken Withdraw;
        internal RpcDeadline? Deadline;
        internal RouteSelection? Selection;
        internal IRequestSubmission? Submission;

        internal void Reset()
        {
            Frame = default;
            Completion = null;
            Direct = null;
            Started = 0;
            Withdraw = default;
            Deadline = null;
            Selection = null;
            Submission = null;
        }

        internal int Size => Completion is Deferred pending ? pending.Size : Frame.Size;

        internal PeerFrame Materialize()
        {
            if (Completion is not Deferred pending) return Frame;
            var message = Frame with { Body = pending.Encode() };
            if (message.Size > pending.Size) throw Capacity();
            return message;
        }

        internal void Fail(Exception error)
        {
            Frame.Tail?.Dispose();
            if (Direct != null) Direct.Flushed(error);
            else if (Completion is ItemWindow window) window.Release(error);
            else Completion!.TrySetException(error);
            Submission?.WriteFailed(error);
        }
    }
    // Bounded per session. The caller only ever holds the receipt, never
    // the recycled work item or its pre-materialization inputs.
    private readonly Stack<Work> _spare = new();
    private readonly Queue<Work>[] _lanes = [new(), new(), new(), new()];
    // Bound metadata independently in each direction of progress. A peer
    // flooding rejected requests cannot consume the control waiters too.
    internal const int MaxProgressWaitersPerLane = 1024;
    private Queue<Work>[]? _waiting;
    private int _waitingBurst;
    // The only producer wake is the idle-to-busy transition. A concurrent
    // shutdown can share this latch because the pump checks cancellation on
    // either wake. The pump always resumes asynchronously from a signal.
    private readonly WakeupSignal _ready = new();
    private readonly Lock _gate = new();
    private readonly long[] _served = new long[4];
    private int _bytes, _burst, _next, _pending;
    internal int ResidentBytes { get { lock (_gate) return _bytes; } }
    private bool _closed;
    private Exception? _interruptedBatch;

    // Only the session takes this cause, after joining RunAsync. Neither
    // cancellation while idle nor a failure before selection dirties the pipe.
    internal Exception? TakeInterruptedBatch() => Interlocked.Exchange(ref _interruptedBatch, null);

    private int Limit(int lane) => limits.SendBytes - (lane == 0 ? 0 :
        limits.ControlReserve + (lane == 1 ? 0 : limits.ResponseReserve));

    // The negotiated maximum describes the body. The writer charges the
    // entire frame, including its header, to the locally derived lane.
    internal int MaxBodySize(PeerOp kind)
    {
        var empty = new PeerFrame(kind, 0, 0, []);
        return Math.Min(maxPayload, Limit(empty.Lane) - empty.Size);
    }

    internal static SharpLinkException Capacity() => new(SharpLinkErrorCode.ResourceExhausted,
        SharpLinkErrorDetails.ResourceExhausted.SendQueueCapacity, "Frame exceeds available send capacity.");

    internal Task Send(PeerFrame frame, CancellationToken withdraw = default, RpcDeadline? deadline = null,
        RouteSelection? selection = null, IRequestSubmission? submission = null)
    {
        return Enqueue(frame, withdraw, deadline, selection, submission, null);
    }

    // A request already has a call to hold its physical receipt. For a
    // scalar response the first observer usually arrives after the flush.
    internal void SendRequest(PeerFrame frame, CancellationToken withdraw, RpcDeadline deadline,
        RouteSelection selection, IRequestSubmission call, IWriteCompletion result)
    {
        if (frame.Kind != PeerOp.Request) throw new ArgumentException("Expected a request.", nameof(frame));
        _ = EnqueueCore(frame, withdraw, deadline, selection, call, null, direct: result);
    }

    // No withdrawal, deferred encoding, or submission callback for replies.
    // The dispatch holds its own lifetime until the writer signals it.
    internal void SendResponse(PeerFrame frame, IWriteCompletion reply)
    {
        if (frame.Kind != PeerOp.Response) throw new ArgumentException("Expected a reply.", nameof(frame));
        _ = EnqueueCore(frame, default, null, null, null, null, direct: reply);
    }

    // A successful result can still turn into a capacity failure. Reserve
    // first, then settle the logical outcome before making the reply visible.
    // Neither candidate suspension (which can enqueue Invalidate) nor a
    // diagnostics callback may run under the writer lock.
    internal Task SendReply(PeerFrame frame, Action accepted)
    {
        if (frame.Kind != PeerOp.Response) throw new ArgumentException("Expected a reply.", nameof(frame));
        var size = frame.Size;
        lock (_gate)
        {
            if (_closed) throw PeerSession.Unavailable();
            if (frame.BodySize > maxPayload || size > Limit(frame.Lane) - _bytes || _waiting != null) throw Capacity();
            _bytes += size;
        }
        try { accepted(); }
        catch
        {
            bool wake;
            lock (_gate)
            {
                _bytes -= size;
                var idle = _pending == 0;
                if (!_closed) AdmitWaiting();
                wake = idle && _pending != 0;
            }
            if (wake) _ready.Signal();
            throw;
        }
        return Enqueue(frame, default, null, null, null, null, reserved: true);
    }

    internal Task SendWhenReady(PeerOp kind, byte origin, long id, int bodySize, Func<byte[]> encode,
        CancellationToken withdraw = default)
    {
        var header = new PeerFrame(kind, origin, id, []);
        if (header.Lane > 1) throw new ArgumentException("Only controls and replies may wait.", nameof(kind));
        if (bodySize < 0 || bodySize > MaxBodySize(kind)) throw Capacity();
        return Enqueue(header, withdraw, null, null, null, null, new Deferred(header.Size + bodySize, encode));
    }

    internal Task SendControl(PeerFrame frame, CancellationToken withdraw = default)
    {
        if (frame.Kind is not (PeerOp.Cancel or PeerOp.Credit or PeerOp.GoAway or PeerOp.Drained or
            PeerOp.Invalidate or PeerOp.Pong) || frame.Tail != null || frame.Body.Length > sizeof(long))
            throw new ArgumentException("Expected a fixed-size control.", nameof(frame));
        return Enqueue(frame, withdraw, null, null, null, null, canDefer: true);
    }

    internal Task SendError(byte origin, long id, Exception error, bool admission = false,
        PeerOp kind = PeerOp.Response, ushort operation = 0)
    {
        if (kind is not (PeerOp.Response or PeerOp.BindAck or PeerOp.Control))
            throw new ArgumentException("Expected a result message.", nameof(kind));
        var status = admission ? PeerFrame.AdmissionResult(error) : PeerFrame.Result(error);
        if (kind == PeerOp.Control) status = PeerSession.Envelope(operation, status);
        return Enqueue(new(kind, origin, id, status), default, null, null, null, null, canDefer: true);
    }

    // Retain only the protocol fields, never an exception, buffer or lease.
    private static Deferred DelayFixed(PeerFrame frame)
    {
        if (frame.Kind is PeerOp.Response or PeerOp.BindAck or PeerOp.Control)
        {
            bool query = frame.Kind == PeerOp.Control;
            ushort operation = query ? BinaryPrimitives.ReadUInt16LittleEndian(frame.Body) : (ushort)0;
            var result = frame.Body.AsSpan(query ? 6 : 0);
            var status = (SharpLinkErrorCode)BinaryPrimitives.ReadInt32LittleEndian(result);
            var detail = BinaryPrimitives.ReadUInt16LittleEndian(result[4..]);
            var refusal = PeerFrame.IsAdmissionRefusal(result);
            return new(frame.Size, () =>
            {
                var failure = new SharpLinkException(status, detail, "Request rejected.");
                if (query) return PeerSession.Envelope(operation, PeerFrame.Result(failure));
                return refusal ? PeerFrame.AdmissionResult(failure) : PeerFrame.Result(failure);
            });
        }
        if (frame.Body.Length == 0) return new(frame.Size, static () => []);
        int length = frame.Body.Length;
        Span<byte> field = stackalloc byte[sizeof(long)];
        field.Clear();
        frame.Body.CopyTo(field);
        var value = BinaryPrimitives.ReadInt64LittleEndian(field);
        return new(frame.Size, () =>
        {
            Span<byte> bytes = stackalloc byte[sizeof(long)];
            BinaryPrimitives.WriteInt64LittleEndian(bytes, value);
            return bytes[..length].ToArray();
        });
    }

    internal void SendItem(PeerFrame frame, ItemWindow window, CancellationToken withdraw = default)
    {
        if (frame.Kind is not (PeerOp.Item or PeerOp.End))
            throw new ArgumentException("Expected a stream item or end.", nameof(frame));
        _ = Enqueue(frame, withdraw, null, null, null, window);
    }

    private Task Enqueue(PeerFrame frame, CancellationToken withdraw, RpcDeadline? deadline, RouteSelection? selection,
        IRequestSubmission? submission, ItemWindow? window, Deferred? deferred = null,
        bool canDefer = false, bool reserved = false)
        => EnqueueCore(frame, withdraw, deadline, selection, submission, window, deferred, canDefer, reserved)!;

    private Task? EnqueueCore(PeerFrame frame, CancellationToken withdraw, RpcDeadline? deadline, RouteSelection? selection,
        IRequestSubmission? submission, ItemWindow? window, Deferred? deferred = null,
        bool canDefer = false, bool reserved = false, IWriteCompletion? direct = null)
    {
        bool wake;
        Task? receipt;
        lock (_gate)
        {
            // Transfer the reservation to the published work or refund it
            // on shutdown. A later waiter cannot displace an accepted reply.
            if (reserved) _bytes -= frame.Size;
            if (_closed) throw PeerSession.Unavailable();
            int lane = frame.Lane;
            int size = deferred?.Size ?? frame.Size;
            if (frame.BodySize > maxPayload || size > Limit(lane)) throw Capacity();
            var wait = !reserved && (size > Limit(lane) - _bytes || _waiting != null);
            if (wait)
            {
                if (deferred == null && !canDefer) throw Capacity();
                _waiting ??= [new(), new()];
                if (_waiting[lane].Count >= MaxProgressWaitersPerLane) throw Capacity();
                deferred ??= DelayFixed(frame);
                frame = frame with { Body = [] };
            }
            TaskCompletionSource? completion = direct != null ? null : (TaskCompletionSource?)deferred ?? window ??
                new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var work = _spare.TryPop(out var spare) ? spare : new Work();
            work.Frame = frame;
            work.Completion = completion;
            work.Direct = direct;
            work.Started = NodeTelemetry.Queued();
            work.Withdraw = withdraw;
            work.Deadline = deadline;
            work.Selection = selection;
            work.Submission = submission;
            receipt = completion?.Task;
            if (wait)
            {
                // Admitted work or a reserved response will drive the
                // pump on publication and retry admission on release.
                var idle = _pending == 0;
                _waiting![lane].Enqueue(work);
                AdmitWaiting();
                wake = idle && _pending != 0;
            }
            else
            {
                frame.Tail?.Retain();
                window?.AddItem();
                _bytes += size;
                _lanes[lane].Enqueue(work);
                // Only an idle pump needs a wakeup. The in-flight turn remains
                // counted until its physical completion or withdrawal.
                wake = ++_pending == 1;
            }
        }
        // Schedule the pump outside the queue lock. A second producer can
        // append to this turn without competing with the wakeup.
        if (wake) _ready.Signal();
        return receipt;
    }

    // Called under _gate. Accumulate room for the next eligible head so
    // a stream of smaller messages cannot postpone a large reply forever.
    private void AdmitWaiting()
    {
        while (_waiting != null)
        {
            bool control = _waiting[0].Count > 0;
            bool reply = _waiting[1].Count > 0;
            if (!control && !reply)
            {
                _waiting = null;
                _waitingBurst = 0;
                return;
            }
            int lane = control && (!reply || _waitingBurst < 16) ? 0 : 1;
            var next = _waiting[lane].Peek();
            if (next.Size > Limit(lane) - _bytes) return;
            _waitingBurst = lane == 0 && reply ? _waitingBurst + 1 : 0;
            _bytes += next.Size;
            ++_pending;
            _lanes[lane].Enqueue(_waiting[lane].Dequeue());
        }
    }

    // A cancelled logical control/credit wait can leave a physical write
    // queued. Its receipt still belongs to this session until the pump exits.
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    internal static async ValueTask WaitForFlushAsync(Task flush, CancellationToken token)
    {
        try { await flush.WaitAsync(token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (!flush.IsCompletedSuccessfully) _ = ObserveWithdrawalAsync(flush);
            throw;
        }

        static async Task ObserveWithdrawalAsync(Task pending)
        {
            try { await pending.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (Exception error)
            {
                System.Diagnostics.Trace.TraceInformation("Control write failed after cancellation: {0}", error);
            }
        }
    }

    private Work? Select(int room)
    {
        if (_burst < 16 && _lanes[0].Count > 0)
        {
            if (_lanes[0].Peek().Size > room) return null;
            ++_burst;
            return _lanes[0].Dequeue();
        }
        // Among runnable lanes choose the least bytes already served. Rotate
        // equal totals, and never accumulate idle credit for a dormant lane.
        int selected = 0;
        for (var i = 0; i < 3; i++)
        {
            var lane = (_next + i) % 3 + 1;
            if (_lanes[lane].Count != 0 && (selected == 0 || _served[lane] < _served[selected]))
                selected = lane;
        }
        // Preserve both the lane cursor and control burst across a batch boundary.
        if (_lanes[selected].Peek().Size > room) return null;
        _burst = 0;
        if (selected == 0) return _lanes[0].Dequeue();
        for (int lane = 1; lane <= 3; lane++)
            if (_lanes[lane].Count == 0) _served[lane] = _served[selected];
        _next = selected;
        return _lanes[selected].Dequeue();
    }

    private bool Prepare(Work work)
    {
        NodeTelemetry.FinishQueue(work.Started, "send");
        if (work.Withdraw.IsCancellationRequested) return Withdraw(work);
        if (work.Deadline is { } deadline)
        {
            // A parent credential can expire while this request waits behind
            // another flush. Never enter its clock under the session send lock.
            if (deadline.Source is { } source)
            {
                try
                {
                    if (source is ForeignParentDeadline parent && parent.Refresh(ref deadline, clock ?? TimeProvider.System))
                        work.Submission?.TightenDeadline(ref deadline);
                    source.Origin?.CheckExpiry();
                }
                catch (Exception error)
                {
                    if (work.Withdraw.IsCancellationRequested || work.Submission?.Withdrawn == true) return Withdraw(work);
                    work.Fail(error);
                    return false;
                }
            }
            var remaining = deadline.GetRemaining(clock ?? TimeProvider.System);
            if (remaining <= TimeSpan.Zero)
            {
                if (work.Submission?.Withdrawn == true) return Withdraw(work);
                work.Fail(PeerSession.Deadline());
                return false;
            }
            BinaryPrimitives.WriteInt64LittleEndian(work.Frame.Body.AsSpan(8), remaining.Ticks);
        }
        // Refresh the deadline before the final selection. A clock callback
        // can be arbitrarily late relative to target retirement or withdrawal.
        bool accepted = work.Selection is { } selection
            ? selection.Session.TrySubmit(selection, work.Submission, ref work.Frame)
            : work.Submission?.TrySubmit() != false;
        if (accepted) return true;
        if (work.Withdraw.IsCancellationRequested || work.Submission?.Withdrawn == true) return Withdraw(work);
        work.Fail(new RpcDeliveryException(false));
        return false;
    }

    private bool Withdraw(Work work)
    {
        // Withdrawal consumed no transport turn. Preserve the lane's
        // opportunity before the next control burst.
        if (work.Frame.Lane != 0)
        {
            _next = work.Frame.Lane - 1;
            _burst = 16;
        }
        work.Frame.Tail?.Dispose();
        if (work.Direct != null) work.Direct.Flushed(new OperationCanceledException(work.Withdraw));
        // One withdrawal releases one entry. The producer and any already
        // submitted prefix still own their shares of the same receipt.
        else if (work.Completion is ItemWindow window) window.Release(new OperationCanceledException(work.Withdraw));
        else work.Completion!.TrySetCanceled(work.Withdraw);
        return false;
    }

    private bool Release(int count, int bytes, bool failed = false)
    {
        lock (_gate)
        {
            _bytes -= bytes;
            _pending -= count;
            if (failed) _closed = true;
            else if (_waiting != null) AdmitWaiting();
            return _pending == 0;
        }
    }

    internal async Task RunAsync(CancellationToken token)
    {
        CancellationTokenSource? progress = null;
        try
        {
            // One timer covers the single pending flush. Even creating it
            // disarmed can throw after a producer has already queued a frame.
            progress = new CancellationTokenSource(Timeout.InfiniteTimeSpan, clock ?? TimeProvider.System);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, progress.Token);
            // One cancellation registration for the entire lifetime of the pump.
            using var shutdown = token.UnsafeRegister(static state => ((WakeupSignal)state!).Signal(), _ready);
            Work[]? batch = null;
            int reusable = 0;
            int burstTurns = 0;
            bool idle = true;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (idle)
                {
                    await _ready.WaitForPumpAsync(preferLocal: burstTurns == 0).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                }
                batch ??= new Work[BatchFrames];
                int count = 0, bytes = 0;
                Work? current = null;
                Exception? failure = null;
                try
                {
                    PeerPayload? direct = null;
                    do
                    {
                        lock (_gate)
                        {
                            // Return cleared entries under the next selection lock.
                            while (reusable != 0)
                            {
                                var spare = batch[--reusable];
                                batch[reusable] = null!;
                                if (_spare.Count < BatchFrames * 2) _spare.Push(spare);
                            }
                            current = Select(count == 0 ? int.MaxValue : BatchBytes - bytes);
                        }
                        if (current == null) break;

                        // Route, deadline and withdrawal checks belong to each
                        // individual submission. Never invoke them under _gate.
                        if (!Prepare(current))
                        {
                            idle = Release(1, current.Size);
                            current = null;
                            break;
                        }
                        var frame = current.Materialize();
                        var work = current;
                        current = null;
                        batch[count++] = work;
                        bytes += work.Size;
                        if (frame.Lane != 0) _served[frame.Lane] += frame.Size;
                        if (frame.Size > BatchBytes && frame.Tail != null)
                        {
                            frame.WritePrefix(output);
                            direct = frame.Tail;
                            break;
                        }
                        // Retain the lease until the physical batch completes.
                        frame.Write(output);
                        // Submission may have made a dependent control ready.
                        // Recheck after writing without waiting for more work.
                    } while (count < BatchFrames && bytes < BatchBytes && Volatile.Read(ref _pending) > count &&
                        !token.IsCancellationRequested);

                    if (count == 0) continue;
                    // WriteAsync flushes both the already buffered prefix and
                    // the retained tail. Keep the same progress timeout and
                    // do not release the owner until this single write settles.
                    var flush = direct == null ? output.FlushAsync(linked.Token) : output.WriteAsync(direct.Bytes, linked.Token);
                    FlushResult result;
                    if (!flush.IsCompleted)
                    {
                        try { progress.CancelAfter(limits.SendTimeout); }
                        catch
                        {
                            // A custom timer can fail after the transport took the tail.
                            // Cancel the write directly and join it before releasing the batch.
                            try { linked.Cancel(); }
                            catch (AggregateException) { /* A callback cannot skip the join. */ }
                            try { await flush.ConfigureAwait(false); }
                            catch (Exception) { /* Preserve the timer failure. */ }
                            throw;
                        }
                        try { result = await flush.ConfigureAwait(false); }
                        finally { progress.CancelAfter(Timeout.InfiniteTimeSpan); }
                    }
                    else result = flush.GetAwaiter().GetResult();
                    if (result.IsCanceled || result.IsCompleted) throw new EndOfStreamException();
                    progress.Token.ThrowIfCancellationRequested();
                }
                catch (Exception error)
                {
                    failure = error;
                    // Earlier entries may already be buffered, even if the
                    // next entry fails validation before we start the flush.
                    if (count != 0) _interruptedBatch = error;

                    // The entry under validation never reached the pipe.
                    if (current != null)
                    {
                        Release(1, current.Size, failed: true);
                        current.Fail(new RpcDeliveryException(false, error));
                    }
                    throw;
                }
                finally
                {
                    // Hold every byte reservation until the one physical flush
                    // settles. Any prefix may have reached the remote endpoint.
                    if (count > 0)
                    {
                        idle = Release(count, bytes, failure != null);
                        // After overlapping writes, use the global queue so a
                        // producer's ready continuations can contribute to the
                        // next flush. Restore local scheduling after one batch
                        // worth of isolated turns. Never wait for more frames.
                        if (!idle || count > 1) burstTurns = BatchFrames;
                        else if (burstTurns > 0) --burstTurns;
                    }
                    for (int i = 0; i < count; ++i)
                    {
                        var submitted = batch[i];
                        if (failure == null)
                        {
                            submitted.Frame.Tail?.Dispose();
                            if (submitted.Direct != null) submitted.Direct.Flushed(null);
                            else if (submitted.Completion is ItemWindow window) window.Release();
                            else submitted.Completion!.TrySetResult();
                        }
                        else submitted.Fail(new RpcDeliveryException(true, failure));
                        submitted.Reset();
                    }
                    reusable = count;
                }
            }
        }
        finally
        {
            // Custom timer disposal can block or re-enter the writer. Close
            // admission and settle every queued receipt before invoking it.
            try { FailPending(); }
            finally { progress?.Dispose(); }
        }
    }

    private void FailPending()
    {
        // All unselected frames leave the queue together. Return every
        // receipt before invoking listeners and keep only the timestamps.
        List<long>? starts = null;
        long ended;
        lock (_gate)
        {
            _closed = true;
            ended = NodeTelemetry.Queued();
            foreach (var queue in _lanes)
                while (queue.TryDequeue(out var discarded))
                {
                    --_pending;
                    _bytes -= discarded.Size;
                    Reject(discarded);
                }
            if (_waiting != null)
            {
                foreach (var queue in _waiting)
                    while (queue.TryDequeue(out var waiter)) Reject(waiter);
                _waiting = null;
            }
        }
        if (starts != null)
            foreach (var started in starts) NodeTelemetry.FinishQueue(started, "send", ended);

        void Reject(Work work)
        {
            if (ended != 0 && work.Started != 0) (starts ??= []).Add(work.Started);
            work.Fail(new RpcDeliveryException(false));
        }
    }
}
