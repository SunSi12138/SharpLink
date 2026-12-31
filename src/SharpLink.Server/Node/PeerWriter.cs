using System.Buffers.Binary;
using System.IO;
using System.IO.Pipelines;

namespace SharpLink;

// All producers await physical flush. A dependent Cancel or End can never
// overtake the request or item that precedes it, even across different lanes.
internal sealed class PeerWriter(PipeWriter output, NodeLimits limits, int maxPayload, TimeProvider? clock = null)
{
    private sealed record Work(PeerFrame Frame, TaskCompletionSource Completion, long Started, CancellationToken Withdraw, RpcDeadline? Deadline);
    private readonly Queue<Work>[] _lanes = [new(), new(), new(), new()];
    private readonly SemaphoreSlim _ready = new(0);
    private readonly Lock _gate = new();
    private int _bytes, _burst, _next;
    private bool _closed;

    internal Task Send(PeerFrame frame, CancellationToken withdraw = default, RpcDeadline? deadline = null)
    {
        lock (_gate)
        {
            if (_closed) throw PeerSession.Unavailable();
            var available = limits.SendBytes - _bytes - (frame.Lane == 0 ? 0 :
                limits.ControlReserve + (frame.Lane == 1 ? 0 : limits.ResponseReserve));
            if (frame.Body.Length > maxPayload || frame.Size > available)
                throw new SharpLinkException(SharpLinkErrorCode.ResourceExhausted,
                    SharpLinkErrorDetails.ResourceExhausted.SendQueueCapacity, "Frame exceeds available send capacity.");
            var work = new Work(frame, new(TaskCreationOptions.RunContinuationsAsynchronously), NodeTelemetry.Queued(), withdraw, deadline);
            _bytes += frame.Size;
            _lanes[frame.Lane].Enqueue(work);
            _ready.Release();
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
        for (var i = 0; i < 3; i++)
        {
            _next = _next % 3 + 1;
            if (_lanes[_next].TryDequeue(out var work)) return work;
        }
        return _lanes[0].Dequeue();
    }

    internal async Task RunAsync(CancellationToken token)
    {
        try
        {
            while (true)
            {
                await _ready.WaitAsync(token).ConfigureAwait(false);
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
                    await work.Frame.FlushAsync(output, token).ConfigureAwait(false);
                    work.Completion.TrySetResult();
                }
                catch (Exception error)
                {
                    work.Completion.TrySetException(new RpcDeliveryException(true, error));
                    throw;
                }
                finally { lock (_gate) _bytes -= work.Frame.Size; }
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
                        discarded.Completion.TrySetException(PeerSession.Unavailable());
                    }
            }
        }
    }
}
