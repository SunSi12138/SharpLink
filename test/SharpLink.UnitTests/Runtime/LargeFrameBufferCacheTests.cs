namespace SharpLink.UnitTests.Runtime;

public sealed class LargeFrameBufferCacheTests
{
    private const int Size = 2 * 1024 * 1024;

    [Test]
    [Arguments(Size / 2 - 1, false)]
    [Arguments(Size / 2, false)]
    [Arguments(Size / 2 + 1, true)]
    [Arguments(Size, true)]
    [Arguments(Size + 1, false)]
    [Arguments(int.MaxValue, false)]
    public void OnlyTheLargeWriterBucketUsesTheHandoff(int minimum, bool fits)
        => Ensure(LargeFrameBufferCache.Fits(minimum) == fits, "wrong growth bucket");

    [Test]
    public async Task ReturnHandsOffOnlyClearedStorageAndNeverReclaimsAnActiveLease()
    {
        var clock = new ManualTimeProvider();
        var backing = new CountingPool();
        var cache = new LargeFrameBufferCache(clock, backing);
        var buffer = cache.Rent(Size / 2 + 1);
        buffer.AsSpan().Fill(0xbd);
        await Task.Run(() => cache.Return(buffer));

        var next = cache.Rent(Size);
        Ensure(ReferenceEquals(buffer, next) && next.AsSpan().IndexOfAnyExcept((byte)0) < 0,
            "a handoff must clear previous data including uncommitted scratch");
        next[0] = 0x72;
        clock.Advance(TimeSpan.FromSeconds(2));
        Ensure(backing.Returns.Count == 0 && next[0] == 0x72,
            "a sweep reclaimed storage belonging to the new lease");
        cache.Return(next);
        clock.Advance(TimeSpan.FromSeconds(2));
        Ensure(backing.Returns.SetEquals([next]) && clock.EarliestTimerTimestamp == long.MaxValue,
            "the idle handoff failed to rearm and drain");
    }

    [Test]
    public void BurstSurplusExpiresEvenWhenTheTopBufferStaysHot()
    {
        var clock = new ManualTimeProvider();
        var backing = new CountingPool();
        var cache = new LargeFrameBufferCache(clock, backing);
        var buffers = new byte[9][];
        for (var i = 0; i < buffers.Length; i++)
            buffers[i] = cache.Rent(Size);
        foreach (var buffer in buffers)
            cache.Return(buffer);
        Ensure(backing.Returns.SetEquals([buffers[8]]), "the handoff exceeded the 16 MiB limit");

        clock.Advance(LargeFrameBufferCache.SweepInterval);
        var active = cache.Rent(Size);
        Ensure(ReferenceEquals(active, buffers[7]), "the most recently returned array should be reused");
        cache.Return(active);
        clock.Advance(LargeFrameBufferCache.SweepInterval);
        Ensure(backing.Returns.Count == 8 && !backing.Returns.Contains(active),
            "a single active frame pinned idle burst capacity");
        clock.Advance(LargeFrameBufferCache.SweepInterval);
        Ensure(backing.Returns.SetEquals(buffers) && clock.EarliestTimerTimestamp == long.MaxValue,
            "the final idle buffer and timer should drain");
    }

    [Test]
    public void SweepCannotReclaimARacingRent()
    {
        var clock = new ManualTimeProvider();
        var backing = new CountingPool();
        var cache = new LargeFrameBufferCache(clock, backing);
        var expected = new HashSet<byte[]>();
        for (var i = 0; i < 4; i++)
            expected.Add(cache.Rent(Size));
        Parallel.ForEach(expected, cache.Return);
        clock.Advance(LargeFrameBufferCache.SweepInterval);

        var leases = new byte[4][];
        Parallel.Invoke(
            () => clock.Advance(LargeFrameBufferCache.SweepInterval),
            () => Parallel.For(0, leases.Length, i => leases[i] = cache.Rent(Size)));
        Ensure(new HashSet<byte[]>(leases).Count == leases.Length && !backing.Returns.Overlaps(leases),
            "the sweep returned an array owned by another thread");
        expected.UnionWith(leases);
        Parallel.ForEach(leases, cache.Return);
        clock.Advance(TimeSpan.FromSeconds(1));
        Ensure(backing.Returns.SetEquals(expected), "a racing lease lost its array");
    }

    [Test]
    public void CacheTimerCannotCaptureTheFirstCallersExecutionContext()
    {
        var clock = new TimerCaptureProbe();
        var suppressed = ExecutionContext.IsFlowSuppressed();
        _ = new LargeFrameBufferCache(clock, new CountingPool());
        Ensure(clock.FlowSuppressed && ExecutionContext.IsFlowSuppressed() == suppressed,
            "timer creation retained or modified caller context");
        if (!suppressed)
        {
            using var flow = ExecutionContext.SuppressFlow();
            _ = new LargeFrameBufferCache(clock, new CountingPool());
            Ensure(ExecutionContext.IsFlowSuppressed(), "timer creation restored an already suppressed context");
        }
    }

    private sealed class TimerCaptureProbe : TimeProvider
    {
        internal bool FlowSuppressed { get; private set; }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            FlowSuppressed = ExecutionContext.IsFlowSuppressed();
            return new ManualTimeProvider().CreateTimer(callback, state, dueTime, period);
        }
    }

    [Test]
    public void HeaderAndLargePayloadRespectTheLeaseAndReleaseTheWriterStorage()
    {
        using var pool = new SharpLinkBufferWriterPool(new BufferWriterPoolOptions { MaxPooledWriters = 1 });
        const int header = 24;
        const int body = Size / 2;
        for (var i = 1; i <= 2; i++)
        {
            var writer = pool.Rent(header + body);
            Ensure(writer.Capacity <= BufferWriterPoolOptions.MaximumRetainedCapacityBytes &&
                   writer.WrittenCount == 0, "the writer shell retained a previous frame");
            writer.GetSpan(header)[..header].Fill((byte)i);
            writer.Advance(header);
            var payload = writer.GetMemory(body);
            Ensure(payload.Length == body && writer.Capacity == Size, "lease exposed the spare bucket capacity");
            payload.Span.Fill(0xb1);
            writer.Advance(body);
            Ensure(writer.WrittenMemory.Length == header + body &&
                   writer.WrittenSpan[..header].IndexOfAnyExcept((byte)i) < 0 &&
                   writer.WrittenSpan[header..].IndexOfAnyExcept((byte)0xb1) < 0,
                "growth changed the frame");
            try
            {
                _ = writer.GetSpan(1);
                throw new InvalidOperationException("a large frame exceeded its lease");
            }
            catch (SharpLinkException ex) when (ex.Code == SharpLinkErrorCode.ResourceExhausted) { }
            pool.Return(writer);
            pool.Return(writer);
            Ensure(pool.RetainedCountForTests == 1, "duplicate return published multiple writer leases");
        }
    }

    private sealed class CountingPool : ArrayPool<byte>
    {
        internal HashSet<byte[]> Returns { get; } = [];

        public override byte[] Rent(int minimumLength)
        {
            Ensure(LargeFrameBufferCache.Fits(minimumLength), "unexpected backing request");
            return new byte[Size];
        }

        public override void Return(byte[] array, bool clearArray = false)
            => Ensure(Returns.Add(array), "the same array was returned twice");
    }

    private static void Ensure(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
