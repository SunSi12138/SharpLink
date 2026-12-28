using System.IO.Pipelines;
using System.Threading.Channels;

namespace SharpLink.Runtime;

/// <summary>
/// Four-lane anti-deadlock priority send scheduler for Protocol v3 Peer RPC (RFC-002 §4):
/// <see cref="RpcFramePriority.Control"/> &gt; <see cref="RpcFramePriority.UnaryResponse"/> &gt;
/// <see cref="RpcFramePriority.Request"/> &gt; <see cref="RpcFramePriority.BulkStream"/>.
/// Outbound requests and bulk streams are capped by <c>normalQueueBudgetBytes</c> while
/// control and response frames retain dedicated headroom so saturated outbound traffic
/// can never starve peer responses or flow-control updates.
/// </summary>
internal sealed class PeerPrioritySendScheduler : IAsyncDisposable
{
    private readonly PipeWriter _output;
    private readonly int _normalQueueBudgetBytes;
    private readonly Channel<byte[]>[] _lanes;
    private readonly SemaphoreSlim _signal = new(0);
    private readonly SemaphoreSlim _normalBudgetGate = new(0);
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _pumpTask;
    private long _normalQueuedBytes;
    private int _disposed;

    public PeerPrioritySendScheduler(PipeWriter output, int normalQueueBudgetBytes = 64 * 1024)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (normalQueueBudgetBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(normalQueueBudgetBytes));

        _output = output;
        _normalQueueBudgetBytes = normalQueueBudgetBytes;
        _lanes =
        [
            CreateLane(), // Control (0)
            CreateLane(), // UnaryResponse (1)
            CreateLane(), // Request (2)
            CreateLane()  // BulkStream (3)
        ];
        _pumpTask = Task.Run(PumpLoopAsync);
    }

    public long NormalQueuedBytes => Volatile.Read(ref _normalQueuedBytes);

    /// <summary>
    /// Enqueues a pre-encoded Protocol v3 frame onto its priority lane.
    /// Control and UnaryResponse frames bypass normal outbound saturation headroom.
    /// </summary>
    public async ValueTask EnqueueAsync(
        byte[] frameBytes,
        RpcFramePriority priority,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(frameBytes);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        var laneIndex = (int)priority;
        if ((uint)laneIndex >= (uint)_lanes.Length)
            throw new ArgumentOutOfRangeException(nameof(priority));

        var isNormalClass = priority is RpcFramePriority.Request or RpcFramePriority.BulkStream;
        if (isNormalClass)
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var current = Volatile.Read(ref _normalQueuedBytes);
                if (current == 0 || current + frameBytes.Length <= _normalQueueBudgetBytes)
                {
                    if (Interlocked.CompareExchange(
                            ref _normalQueuedBytes,
                            current + frameBytes.Length,
                            current) == current)
                    {
                        break;
                    }
                    continue;
                }

                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _cts.Token);
                try
                {
                    await _normalBudgetGate.WaitAsync(linked.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && Volatile.Read(ref _disposed) != 0)
                {
                    throw new SharpLinkException(SharpLinkErrorCode.ConnectionClosed, "Peer send scheduler is closed.");
                }
            }
        }

        if (!_lanes[laneIndex].Writer.TryWrite(frameBytes))
        {
            if (isNormalClass)
                ReleaseNormalBytes(frameBytes.Length);
            throw new SharpLinkException(SharpLinkErrorCode.ConnectionClosed, "Peer send scheduler is closed.");
        }

        _signal.Release();
    }

    private async Task PumpLoopAsync()
    {
        var token = _cts.Token;
        try
        {
            while (!token.IsCancellationRequested)
            {
                await _signal.WaitAsync(token).ConfigureAwait(false);
                await DrainByPriorityAsync(token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch
        {
            // Transport fault surfaces on read/dispose path.
        }
    }

    private async ValueTask DrainByPriorityAsync(CancellationToken token)
    {
        while (TryDequeueHighestPriority(out var frame, out var isNormalClass))
        {
            var dest = _output.GetSpan(frame.Length);
            frame.CopyTo(dest);
            _output.Advance(frame.Length);

            var flush = await _output.FlushAsync(token).ConfigureAwait(false);
            if (isNormalClass)
                ReleaseNormalBytes(frame.Length);

            if (flush.IsCanceled || flush.IsCompleted)
                return;
        }
    }

    private bool TryDequeueHighestPriority(out byte[] frame, out bool isNormalClass)
    {
        for (var i = 0; i < _lanes.Length; i++)
        {
            if (_lanes[i].Reader.TryRead(out frame!))
            {
                isNormalClass = i >= (int)RpcFramePriority.Request;
                return true;
            }
        }

        frame = null!;
        isNormalClass = false;
        return false;
    }

    private void ReleaseNormalBytes(int bytes)
    {
        Interlocked.Add(ref _normalQueuedBytes, -bytes);
        if (_normalBudgetGate.CurrentCount == 0)
            _normalBudgetGate.Release();
    }

    private static Channel<byte[]> CreateLane()
        => Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false
        });

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        foreach (var lane in _lanes)
            lane.Writer.TryComplete();

        _cts.Cancel();
        try { await _pumpTask.ConfigureAwait(false); }
        catch { }

        _cts.Dispose();
        _signal.Dispose();
        _normalBudgetGate.Dispose();
    }
}
