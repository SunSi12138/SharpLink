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
        lock (_gate)
        {
            if (_closed) throw PeerSession.Unavailable();
            var available = limits.SendBytes - _bytes - (frame.Lane == 0 ? 0 :
                limits.ControlReserve + (frame.Lane == 1 ? 0 : limits.ResponseReserve));
            if (frame.Body.Length > maxPayload || frame.Size > available)
                throw new SharpLinkException(SharpLinkErrorCode.ResourceExhausted,
                    SharpLinkErrorDetails.ResourceExhausted.SendQueueCapacity, "Frame exceeds available send capacity.");
            var work = new Work(frame, new(TaskCreationOptions.RunContinuationsAsynchronously), NodeTelemetry.Queued(), withdraw, deadline, selection, attempt, submission);
            _bytes += frame.Size;
            _lanes[frame.Lane].Enqueue(work);
            // Only an idle pump needs a wakeup. The in-flight turn remains
            // counted until its physical completion or withdrawal.
            if (++_pending == 1) _ready.Release();
            return work.Completion.Task;
        }
    }

    private Work Select()
    {
        if (_burst < 16 && _lanes[0].Count > 0)
        {
            ++_burst;
            return _lanes[0].Dequeue();
        }
        _burst = 0;
        // Among runnable lanes choose the least bytes already served. Rotate
        // equal totals, and never accumulate idle credit for a dormant lane.
        int selected = 0;
        for (var i = 0; i < 3; i++)
        {
            var lane = (_next + i) % 3 + 1;
            if (_lanes[lane].Count != 0 && (selected == 0 || _served[lane] < _served[selected]))
                selected = lane;
        }
        if (selected == 0) return _lanes[0].Dequeue();
        for (int lane = 1; lane <= 3; lane++)
            if (_lanes[lane].Count == 0) _served[lane] = _served[selected];
        _next = selected;
        return _lanes[selected].Dequeue();
    }

    internal async Task RunAsync(CancellationToken token)
    {
        // Only one flush can be pending. Reuse its timer and cancellation source
        // for the session and leave the timer disarmed for synchronous writes.
        using var progress = new CancellationTokenSource(Timeout.InfiniteTimeSpan, clock ?? TimeProvider.System);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, progress.Token);
        try
        {
            bool idle = true;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (idle) await _ready.WaitAsync(token).ConfigureAwait(false);
                Work work;
                lock (_gate) work = Select();
                NodeTelemetry.FinishQueue(work.Started, "send");
                try
                {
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
                        continue;
                    }
                    if (work.Selection is { CanSubmit: false })
                    {
                        work.Completion.TrySetException(new RpcDeliveryException(false));
                        continue;
                    }
                    if (work.Deadline is { } deadline)
                    {
                        var remaining = deadline.GetRemaining(clock ?? TimeProvider.System);
                        if (remaining <= TimeSpan.Zero)
                        {
                            work.Completion.TrySetException(PeerSession.Deadline());
                            continue;
                        }
                        BinaryPrimitives.WriteInt64LittleEndian(work.Frame.Body.AsSpan(8), remaining.Ticks);
                    }
                    if (work.Submission?.TrySubmit() == false)
                    {
                        work.Completion.TrySetException(new RpcDeliveryException(false));
                        continue;
                    }
                    if (work.Frame.Lane != 0) _served[work.Frame.Lane] += work.Frame.Size;
                    work.Attempt?.Submitted();
                    var flush = work.Frame.FlushAsync(output, linked.Token);
                    if (!flush.IsCompleted)
                    {
                        progress.CancelAfter(limits.SendTimeout);
                        try { await flush.ConfigureAwait(false); }
                        finally { progress.CancelAfter(Timeout.InfiniteTimeSpan); }
                    }
                    else flush.GetAwaiter().GetResult();
                    progress.Token.ThrowIfCancellationRequested();
                    work.Completion.TrySetResult();
                }
                catch (Exception error)
                {
                    work.Completion.TrySetException(new RpcDeliveryException(true, error));
                    throw;
                }
                finally
                {
                    lock (_gate)
                    {
                        _bytes -= work.Frame.Size;
                        idle = --_pending == 0;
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
                        _bytes -= discarded.Frame.Size;
                        discarded.Completion.TrySetException(new RpcDeliveryException(false));
                    }
            }
        }
    }
}
