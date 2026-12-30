namespace SharpLink.Runtime;

// A producer and the send pump commonly run on different threads. Keep a
// small cross-thread handoff for the largest predicted writer bucket before
// giving storage back to ArrayPool's thread-local slots. Only byte arrays
// cross this boundary, never writers, contexts or frame completion state.
internal sealed class LargeFrameBufferCache
{
    internal const int BufferBytes = 2 * 1024 * 1024;
    internal const int MaxBuffers = 8;
    internal static readonly TimeSpan SweepInterval = TimeSpan.FromMilliseconds(250);

    // A scheduled sweep roots its callback until it fires. Never postpone
    // unloading a private runtime copy to keep its array cache alive.
    internal static readonly LargeFrameBufferCache? Shared =
        Environment.Is64BitProcess && !typeof(LargeFrameBufferCache).Assembly.IsCollectible
            ? new(TimeProvider.System, ArrayPool<byte>.Shared)
            : null;

    private readonly Lock _gate = new();
    private readonly byte[]?[] _buffers = new byte[MaxBuffers][];
    private readonly ArrayPool<byte> _pool;
    private readonly ITimer _timer;
    private bool _armed;
    private int _count;
    private int _cold;

    internal LargeFrameBufferCache(TimeProvider clock, ArrayPool<byte> pool)
    {
        _pool = pool;
        // The shared timer must never capture the first caller's AsyncLocals.
        if (ExecutionContext.IsFlowSuppressed())
            _timer = CreateTimer(clock);
        else
        {
            using var flow = ExecutionContext.SuppressFlow();
            _timer = CreateTimer(clock);
        }
    }

    private ITimer CreateTimer(TimeProvider clock)
        => clock.CreateTimer(static state => ((LargeFrameBufferCache)state!).Sweep(), this,
            Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

    internal static bool Fits(int minimum)
        => minimum is > BufferBytes / 2 and <= BufferBytes;

    internal byte[] Rent(int minimum)
    {
        Debug.Assert(Fits(minimum));
        lock (_gate)
        {
            if (_count != 0)
            {
                var buffer = _buffers[--_count]!;
                _buffers[_count] = null;
                _cold = Math.Min(_cold, _count);
                return buffer;
            }
        }
        return _pool.Rent(minimum);
    }

    internal void Return(byte[] buffer)
    {
        Debug.Assert(buffer.Length == BufferBytes);
        // Clear the entire bucket, including codec scratch beyond WrittenCount.
        // No application data survives in the shared handoff.
        buffer.AsSpan().Clear();
        lock (_gate)
        {
            if (_count < MaxBuffers)
            {
                if (!_armed)
                    _armed = _timer.Change(SweepInterval, Timeout.InfiniteTimeSpan);
                if (_armed)
                {
                    _buffers[_count++] = buffer;
                    return;
                }
            }
        }
        _pool.Return(buffer);
    }

    private void Sweep()
    {
        // The bottom of the stack stayed idle for an entire interval. Reclaim
        // it even if another connection continually rents the top buffer.
        ExpiredBuffers expired = default;
        int count;
        lock (_gate)
        {
            count = _cold;
            if (count > 0)
            {
                for (var i = 0; i < count; i++)
                    expired[i] = _buffers[i];
                _count -= count;
                Array.Copy(_buffers, count, _buffers, 0, _count);
                Array.Clear(_buffers, _count, count);
            }
            _cold = _count;
            _armed = _count > 0 && _timer.Change(SweepInterval, Timeout.InfiniteTimeSpan);
        }
        // ArrayPool events may run arbitrary listeners. Keep them outside the gate.
        for (var i = 0; i < count; i++)
            _pool.Return(expired[i]!);
    }

    [InlineArray(MaxBuffers)]
    private struct ExpiredBuffers
    {
        private byte[]? _element0;
    }
}
