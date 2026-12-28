using System.IO.Pipelines;

namespace SharpLink.UnitTests.Protocol;

/// <summary>
/// Test scheduler for the pipe-based peer model. Production scheduling lives in
/// SharpLink.Runtime/RpcSession.SendPump.Lanes.cs.
/// One writer, four FIFO lanes. Budget reservations include the frame in FlushAsync.
/// Responses and control frames have independent capacity even under bulk backpressure.
/// </summary>
internal sealed class PeerPrioritySendScheduler : IAsyncDisposable
{
    private sealed record Frame(byte[] Bytes, RpcFramePriority Priority, CancellationToken Token,
        TaskCompletionSource<Exception?>? Completion);

    private readonly Lock _gate = new();
    private readonly Queue<Frame>[] _lanes = [new(), new(), new(), new()];
    private readonly long[] _bytes = new long[3];
    private readonly int[] _capacity;
    private readonly PipeWriter _output;
    private readonly Action<Exception>? _onFault;
    private readonly SemaphoreSlim _signal = new(0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _pump;
    private TaskCompletionSource? _space;
    private TaskCompletionSource? _idle;
    private Frame? _writing;
    private Exception? _fault;
    private int _disposed;

    public PeerPrioritySendScheduler(PipeWriter output, int normalQueueBudgetBytes = 64 * 1024,
        Action<Exception>? onFault = null)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(normalQueueBudgetBytes);
        _output = output;
        _capacity = [64 * 1024, Math.Max(normalQueueBudgetBytes, 64 * 1024), normalQueueBudgetBytes];
        _onFault = onFault;
        _pump = Task.Run(PumpAsync);
    }

    public long NormalQueuedBytes { get { lock (_gate) return _bytes[2]; } }

    private static int Budget(RpcFramePriority priority) => Math.Min(2, (int)priority);

    private bool TryReserveLocked(Frame frame)
    {
        if (_fault is not null)
            throw _fault;

        var index = Budget(frame.Priority);
        // Permit a single frame exceeding the queue budget on an otherwise empty lane.
        if (_bytes[index] != 0 && _bytes[index] + frame.Bytes.Length > _capacity[index])
            return false;
        _bytes[index] += frame.Bytes.Length;
        _lanes[(int)frame.Priority].Enqueue(frame);
        _signal.Release();
        return true;
    }

    // Readers must never wait for writer space. A full control/rejection lane is terminal,
    // so refusing a frame cannot leave the remote caller waiting without a response.
    public void Post(byte[] frameBytes, RpcFramePriority priority)
    {
        if (priority is not (RpcFramePriority.Control or RpcFramePriority.UnaryResponse))
            throw new ArgumentOutOfRangeException(nameof(priority));
        lock (_gate)
        {
            if (!TryReserveLocked(new Frame(frameBytes, priority, default, null)))
                throw new SharpLinkException(SharpLinkErrorCode.ResourceExhausted, "Peer progress queue is full.");
        }
    }

    // Completion means the frame was flushed. Cancellation after publication may race a write,
    // so the caller still sends a Cancel. A canceled request waiting in a lane is skipped.
    public async ValueTask EnqueueAsync(byte[] frameBytes, RpcFramePriority priority,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(frameBytes);
        ArgumentOutOfRangeException.ThrowIfZero(frameBytes.Length);
        if ((uint)priority >= (uint)_lanes.Length)
            throw new ArgumentOutOfRangeException(nameof(priority));

        var completion = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var frame = new Frame(frameBytes, priority, cancellationToken, completion);
        while (true)
        {
            Task available;
            lock (_gate)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (TryReserveLocked(frame))
                    break;
                available = (_space ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
            }
            await available.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        var failure = await completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        if (failure is not null)
            throw failure;
    }

    public async Task WaitForIdleAsync(CancellationToken token)
    {
        Task idle;
        lock (_gate)
        {
            if (_fault is not null)
                throw _fault;
            if (_bytes[0] + _bytes[1] + _bytes[2] == 0)
                return;
            idle = (_idle ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }
        await idle.WaitAsync(token).ConfigureAwait(false);
        lock (_gate)
        {
            if (_fault is not null)
                throw _fault;
        }
    }

    private Frame NextLocked()
    {
        foreach (var lane in _lanes)
            if (lane.TryDequeue(out var frame))
                return frame;
        throw new InvalidOperationException("Peer writer woke without a reserved frame.");
    }

    private async Task PumpAsync()
    {
        var token = _stop.Token;
        try
        {
            while (true)
            {
                await _signal.WaitAsync(token).ConfigureAwait(false);
                Frame frame;
                lock (_gate)
                {
                    if (_fault is not null)
                        return;
                    frame = _writing = NextLocked();
                }

                if (!frame.Token.IsCancellationRequested)
                {
                    var result = await _output.WriteAsync(frame.Bytes, token).ConfigureAwait(false);
                    if (result.IsCanceled || result.IsCompleted)
                        throw Closed();
                }
                lock (_gate)
                {
                    if (_fault is not null)
                        return;
                    _writing = null;
                    _bytes[Budget(frame.Priority)] -= frame.Bytes.Length;
                    frame.Completion?.TrySetResult(frame.Token.IsCancellationRequested
                        ? new OperationCanceledException(frame.Token) : null);
                    _space?.TrySetResult();
                    _space = null;
                    if (_bytes[0] + _bytes[1] + _bytes[2] == 0)
                    {
                        _idle?.TrySetResult();
                        _idle = null;
                    }
                }
            }
        }
        catch (Exception error)
        {
            if (Abort(error))
                _onFault?.Invoke(error);
        }
    }

    private static SharpLinkException Closed()
        => new(SharpLinkErrorCode.ConnectionClosed, "Peer transport writer closed.");

    public bool Abort(Exception error)
    {
        lock (_gate)
        {
            if (_fault is not null)
                return false;
            _fault = error;
            _writing?.Completion?.TrySetResult(error);
            _writing = null;
            foreach (var lane in _lanes)
                while (lane.TryDequeue(out var frame))
                    frame.Completion?.TrySetResult(error);
            Array.Clear(_bytes);
            _space?.TrySetResult();
            _idle?.TrySetResult();
            // Complete the stop signal before another caller can finish DisposeAsync.
            _stop.Cancel();
            return true;
        }
    }

    public async ValueTask DisposeAsync()
    {
        Abort(Closed());
        await _pump.ConfigureAwait(false);
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _stop.Dispose();
            _signal.Dispose();
        }
    }
}
