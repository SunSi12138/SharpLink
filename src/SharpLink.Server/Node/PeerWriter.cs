using System.Buffers.Binary;
using System.IO;
using System.IO.Pipelines;

namespace SharpLink;

internal interface IRequestSubmission
{
    bool TrySubmit();
}

// All producers await physical flush. A dependent Cancel or End can never
// overtake the request or item that precedes it, even across different lanes.
internal sealed class PeerWriter(PipeWriter output, NodeLimits limits, int maxPayload, TimeProvider? clock = null)
{
    // Coalesce only ready frames. Never wait for a batch to fill, or place a
    // large frame behind submitted work in the same physical flush.
    private const int BatchFrames = 16;
    private const int BatchBytes = 4096;
    private sealed record Work(PeerFrame Frame, TaskCompletionSource Completion, long Started, CancellationToken Withdraw,
        RpcDeadline? Deadline, RouteSelection? Selection, NodeTelemetry.Scope? Attempt, IRequestSubmission? Submission);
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
        bool wake;
        Work work;
        lock (_gate)
        {
            if (_closed) throw PeerSession.Unavailable();
            var available = limits.SendBytes - _bytes - (frame.Lane == 0 ? 0 :
                limits.ControlReserve + (frame.Lane == 1 ? 0 : limits.ResponseReserve));
            if (frame.Body.Length > maxPayload || frame.Size > available)
                throw new SharpLinkException(SharpLinkErrorCode.ResourceExhausted,
                    SharpLinkErrorDetails.ResourceExhausted.SendQueueCapacity, "Frame exceeds available send capacity.");
            work = new Work(frame, new(TaskCreationOptions.RunContinuationsAsynchronously), NodeTelemetry.Queued(), withdraw, deadline, selection, attempt, submission);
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
            work.Completion.TrySetCanceled(work.Withdraw);
            return false;
        }
        if (work.Selection is { CanSubmit: false })
        {
            work.Completion.TrySetException(new RpcDeliveryException(false));
            return false;
        }
        if (work.Deadline is { } deadline)
        {
            var remaining = deadline.GetRemaining(clock ?? TimeProvider.System);
            if (remaining <= TimeSpan.Zero)
            {
                work.Completion.TrySetException(PeerSession.Deadline());
                return false;
            }
            BinaryPrimitives.WriteInt64LittleEndian(work.Frame.Body.AsSpan(8), remaining.Ticks);
        }
        if (work.Submission?.TrySubmit() == false)
        {
            work.Completion.TrySetException(new RpcDeliveryException(false));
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
            TaskCompletionSource[]? batch = null;
            bool idle = true;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (idle) await _ready.WaitAsync(token).ConfigureAwait(false);
                batch ??= new TaskCompletionSource[BatchFrames];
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
                        batch[count++] = work.Completion;
                        bytes += work.Frame.Size;
                        if (work.Frame.Lane != 0) _served[work.Frame.Lane] += work.Frame.Size;
                        work.Attempt?.Submitted();
                        work.Frame.Write(output);
                    } while (more && count < BatchFrames && bytes < BatchBytes && !token.IsCancellationRequested);

                    if (count == 0) continue;
                    var flush = output.FlushAsync(linked.Token);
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
                        current.Completion.TrySetException(new RpcDeliveryException(false, error));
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
                        var completion = batch[i];
                        batch[i] = null!;
                        if (failure == null) completion.TrySetResult();
                        else completion.TrySetException(new RpcDeliveryException(true, failure));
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
                        discarded.Completion.TrySetException(new RpcDeliveryException(false));
                    }
            }
        }
    }
}
