using System.Buffers.Binary;
using System.IO;
using System.IO.Pipelines;

namespace SharpLink;

internal interface IRequestSubmission
{
    bool TrySubmit();
    // Must only signal an asynchronous waiter. Can run during writer teardown.
    void WriteFailed(Exception error);
}

// All producers await physical flush. A dependent Cancel or End can never
// overtake the request or item that precedes it, even across different lanes.
internal sealed class PeerWriter(PipeWriter output, NodeLimits limits, int maxPayload, TimeProvider? clock = null)
{
    // Coalesce only ready frames. Never wait for a batch to fill, or place a
    // large frame behind submitted work in the same physical flush.
    private const int BatchFrames = 16;
    private const int BatchBytes = 4096;
    // A stream producer can be suspended between two items. Keep its hold
    // until it stops enqueueing, plus one for every accepted physical write.
    // Only the producer awaits the result, once, before any terminal frame.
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
            else TrySetException(_failure);
        }

        internal Task Finish()
        {
            Release();
            return Task;
        }
    }

    private sealed record Work(PeerFrame Frame, TaskCompletionSource Completion, long Started, CancellationToken Withdraw,
        RpcDeadline? Deadline, RouteSelection? Selection, NodeTelemetry.Scope? Attempt, IRequestSubmission? Submission)
    {
        internal void Fail(Exception error)
        {
            Frame.Tail?.Dispose();
            if (Completion is ItemWindow window) window.Release(error);
            else Completion.TrySetException(error);
            Submission?.WriteFailed(error);
        }
    }
    private readonly Queue<Work>[] _lanes = [new(), new(), new(), new()];
    private readonly SemaphoreSlim _ready = new(0, 1);
    private readonly Lock _gate = new();
    private readonly long[] _served = new long[4];
    private int _bytes, _burst, _next, _pending;
    internal int ResidentBytes { get { lock (_gate) return _bytes; } }
    private bool _closed;

    internal Task Send(PeerFrame frame, CancellationToken withdraw = default, RpcDeadline? deadline = null,
        RouteSelection? selection = null, NodeTelemetry.Scope? attempt = null, IRequestSubmission? submission = null)
    {
        return Enqueue(frame, withdraw, deadline, selection, attempt, submission, null);
    }

    internal void SendItem(PeerFrame frame, ItemWindow window)
    {
        if (frame.Kind != PeerOp.Item) throw new ArgumentException("Expected a stream item.", nameof(frame));
        _ = Enqueue(frame, default, null, null, null, null, window);
    }

    private Task Enqueue(PeerFrame frame, CancellationToken withdraw, RpcDeadline? deadline, RouteSelection? selection,
        NodeTelemetry.Scope? attempt, IRequestSubmission? submission, ItemWindow? window)
    {
        bool wake;
        Work work;
        lock (_gate)
        {
            if (_closed) throw PeerSession.Unavailable();
            var available = limits.SendBytes - _bytes - (frame.Lane == 0 ? 0 :
                limits.ControlReserve + (frame.Lane == 1 ? 0 : limits.ResponseReserve));
            if (frame.BodySize > maxPayload || frame.Size > available)
                throw new SharpLinkException(SharpLinkErrorCode.ResourceExhausted,
                    SharpLinkErrorDetails.ResourceExhausted.SendQueueCapacity, "Frame exceeds available send capacity.");
            work = new Work(frame, window ?? new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
                NodeTelemetry.Queued(), withdraw, deadline, selection, attempt, submission);
            frame.Tail?.Retain();
            window?.AddItem();
            _bytes += frame.Size;
            _lanes[frame.Lane].Enqueue(work);
            // Only an idle pump needs a wakeup. The in-flight turn remains
            // counted until its physical completion or withdrawal.
            wake = ++_pending == 1;
        }
        // Schedule the pump outside the queue lock. A second producer can
        // append to this turn without competing with the semaphore wakeup.
        if (wake) _ready.Release();
        return work.Completion.Task;
    }

    // A cancelled logical control/credit wait can leave a physical write
    // queued. Its receipt still belongs to this session until the pump exits.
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
            if (_lanes[0].Peek().Frame.Size > room) return null;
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
        if (_lanes[selected].Peek().Frame.Size > room) return null;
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
        if (work.Withdraw.IsCancellationRequested)
        {
            // Withdrawal consumed no transport turn. Preserve the
            // lane's opportunity before the next control burst.
            if (work.Frame.Lane != 0)
            {
                _next = work.Frame.Lane - 1;
                _burst = 16;
            }
            work.Frame.Tail?.Dispose();
            work.Completion.TrySetCanceled(work.Withdraw);
            return false;
        }
        if (work.Selection is { CanSubmit: false })
        {
            work.Fail(new RpcDeliveryException(false));
            return false;
        }
        if (work.Deadline is { } deadline)
        {
            var remaining = deadline.GetRemaining(clock ?? TimeProvider.System);
            if (remaining <= TimeSpan.Zero)
            {
                work.Fail(PeerSession.Deadline());
                return false;
            }
            BinaryPrimitives.WriteInt64LittleEndian(work.Frame.Body.AsSpan(8), remaining.Ticks);
        }
        if (work.Submission?.TrySubmit() == false)
        {
            work.Fail(new RpcDeliveryException(false));
            return false;
        }
        return true;
    }

    private bool Release(int count, int bytes)
    {
        lock (_gate)
        {
            _bytes -= bytes;
            return (_pending -= count) == 0;
        }
    }

    internal async Task RunAsync(CancellationToken token)
    {
        // Only one flush can be pending. Reuse its timer and cancellation source
        // for the session and leave the timer disarmed for synchronous writes.
        using var progress = new CancellationTokenSource(Timeout.InfiniteTimeSpan, clock ?? TimeProvider.System);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, progress.Token);
        try
        {
            Work[]? batch = null;
            bool idle = true;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (idle) await _ready.WaitAsync(token).ConfigureAwait(false);
                batch ??= new Work[BatchFrames];
                int count = 0, bytes = 0;
                Work? current = null;
                Exception? failure = null;
                try
                {
                    bool more;
                    do
                    {
                        lock (_gate)
                        {
                            current = Select(count == 0 ? int.MaxValue : BatchBytes - bytes);
                            more = _pending > count + 1;
                        }
                        if (current == null) break;

                        // Route, deadline and withdrawal checks belong to each
                        // individual submission. Never invoke them under _gate.
                        if (!Prepare(current))
                        {
                            idle = Release(1, current.Frame.Size);
                            current = null;
                            break;
                        }
                        var work = current;
                        current = null;
                        batch[count++] = work;
                        bytes += work.Frame.Size;
                        if (work.Frame.Lane != 0) _served[work.Frame.Lane] += work.Frame.Size;
                        work.Attempt?.Submitted();
                        work.Frame.WritePrefix(output);
                        if (work.Frame.Tail != null) break;
                    } while (more && count < BatchFrames && bytes < BatchBytes && !token.IsCancellationRequested);

                    if (count == 0) continue;
                    // WriteAsync flushes both the already buffered prefix and
                    // the retained tail. Keep the same progress timeout and
                    // do not release the owner until this single write settles.
                    var tail = batch[count - 1].Frame.Tail;
                    var flush = tail == null ? output.FlushAsync(linked.Token) : output.WriteAsync(tail.Bytes, linked.Token);
                    FlushResult result;
                    if (!flush.IsCompleted)
                    {
                        progress.CancelAfter(limits.SendTimeout);
                        try { result = await flush.ConfigureAwait(false); }
                        finally { progress.CancelAfter(Timeout.InfiniteTimeSpan); }
                    }
                    else result = flush.GetAwaiter().GetResult();
                    if (result.IsCanceled || result.IsCompleted) throw new EndOfStreamException();
                    progress.Token.ThrowIfCancellationRequested();
                }
                catch (Exception error)
                {
                    // The entry under validation never reached the pipe.
                    if (current != null)
                    {
                        Release(1, current.Frame.Size);
                        current.Fail(new RpcDeliveryException(false, error));
                    }
                    failure = error;
                    throw;
                }
                finally
                {
                    // Hold every byte reservation until the one physical flush
                    // settles. Any prefix may have reached the remote endpoint.
                    if (count > 0) idle = Release(count, bytes);
                    for (int i = 0; i < count; ++i)
                    {
                        var submitted = batch[i];
                        batch[i] = null!;
                        if (failure == null)
                        {
                            submitted.Frame.Tail?.Dispose();
                            if (submitted.Completion is ItemWindow window) window.Release();
                            else submitted.Completion.TrySetResult();
                        }
                        else submitted.Fail(new RpcDeliveryException(true, failure));
                    }
                }
            }
        }
        finally
        {
            lock (_gate)
            {
                _closed = true;
                foreach (var queue in _lanes)
                    while (queue.TryDequeue(out var discarded))
                    {
                        --_pending;
                        _bytes -= discarded.Frame.Size;
                        discarded.Fail(new RpcDeliveryException(false));
                    }
            }
        }
    }
}
