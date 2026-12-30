using System.IO.Pipelines;
using System.Runtime.InteropServices;

namespace SharpLink.UnitTests.Runtime;

public sealed class TcpReadBufferCacheTests
{
    [Test]
    public async Task SparseReadersOnDifferentWorkersReuseOneClearedBlock()
    {
        var cache = new TcpReadBufferCache();
        var initial = await ReadAsync(cache, 0x7a, StreamTransportConnection.ReadBufferBytes);
        var previous = initial.Block;
        var returningThread = Environment.CurrentManagedThreadId;
        await initial.DisposeAsync();

        await Task.Factory.StartNew(async () =>
        {
            Ensure(Environment.CurrentManagedThreadId != returningThread, "expected a different reader thread");
            await using var next = await ReadAsync(cache, 0x31);
            Ensure(ReferenceEquals(previous, next.Block), "a sparse reader stranded its block on another worker");
            Ensure(next.Block[0] == 0x31 && next.Block.AsSpan(1).IndexOfAnyExcept((byte)0) < 0,
                "a new reader inherited the previous payload");
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();
    }

    [Test]
    public async Task SimultaneousSegmentsAreDistinctAndOnlyOneCachefulSurvivesABurst()
    {
        var arrays = new TrackingPool();
        var cache = new TcpReadBufferCache(arrays);
        var first = await BurstAsync(cache);
        Ensure(arrays.Returned == 8, "a full cache did not return all excess segments to the pool");
        var second = await BurstAsync(cache);
        first.IntersectWith(second);
        Ensure(first.Count == TcpReadBufferCache.Capacity, "the idle cache lost blocks or exceeded its bound");
        Ensure(arrays.Returned == 16, "excess segments were not returned on a later burst");
    }

    [Test]
    public async Task LargerPoolArraysExposeOnlyOneCleanSegmentAndBypassTheIdleCache()
    {
        var size = StreamTransportConnection.ReadBufferBytes;
        var arrays = new TrackingPool(extraBytes: size);
        var cache = new TcpReadBufferCache(arrays);
        using var stream = new MemoryStream(new byte[size + 1]);
        var reader = cache.CreateReader(stream);
        try
        {
            var result = await reader.ReadAsync();
            Ensure(result.Buffer.Length == size &&
                MemoryMarshal.TryGetArray(result.Buffer.First, out var segment) &&
                segment.Array is { } array && array.Length == 2 * size &&
                array.AsSpan(size).IndexOfAnyExcept((byte)0) < 0,
                "the reader exposed pool contents or exceeded the configured segment size");
            reader.AdvanceTo(result.Buffer.End);
        }
        finally { await reader.CompleteAsync(); }
        Ensure(arrays.Returned == 1, "a larger array exceeded the idle storage budget");
    }

    private sealed class TrackingPool(int extraBytes = 0) : ArrayPool<byte>
    {
        private int _returned;
        internal int Returned => Volatile.Read(ref _returned);

        public override byte[] Rent(int minimumLength)
        {
            var array = new byte[minimumLength + extraBytes];
            Array.Fill(array, (byte)0x7a);
            return array;
        }

        public override void Return(byte[] array, bool clearArray = false)
        {
            Ensure(clearArray, "a TCP payload was returned to the shared pool without clearing");
            Array.Clear(array);
            Interlocked.Increment(ref _returned);
        }
    }

    [Test]
    public async Task PendingCompletionCannotReclaimAnUnadvancedReadOrClearItsSuccessor()
    {
        var cache = new TcpReadBufferCache();
        var held = await ReadAsync(cache, 0x4a);
        var completing = held.Reader.CompleteAsync().AsTask();
        await using var other = await ReadAsync(cache, 0x5b);
        Ensure(!completing.IsCompleted && !ReferenceEquals(held.Block, other.Block) && held.Block[0] == 0x4a,
            "a retained read lost ownership during completion");

        await held.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        await completing;
        await using var successor = await ReadAsync(cache, 0x6c);
        Ensure(ReferenceEquals(held.Block, successor.Block), "the released segment was not handed back");
        await held.Reader.CompleteAsync();
        Ensure(successor.Block[0] == 0x6c && other.Block[0] == 0x5b, "repeated completion cleared an active read");
    }

    private static async Task<HashSet<byte[]>> BurstAsync(TcpReadBufferCache cache)
    {
        var held = new Lease[TcpReadBufferCache.Capacity + 8];
        await Parallel.ForAsync(0, held.Length, async (i, _) =>
        {
            held[i] = await ReadAsync(cache, (byte)(i + 1));
        });
        var blocks = new HashSet<byte[]>();
        for (var i = 0; i < held.Length; i++)
            Ensure(blocks.Add(held[i].Block) && held[i].Block[0] == i + 1, "two live readers shared storage");
        await Parallel.ForEachAsync(held, (lease, _) => lease.DisposeAsync());
        return blocks;
    }

    private static async Task<Lease> ReadAsync(TcpReadBufferCache cache, byte marker, int size = 1)
    {
        var bytes = new byte[size];
        Array.Fill(bytes, marker);
        var stream = new MemoryStream(bytes);
        var reader = new ReadOwnershipPipeReader(cache.CreateReader(stream));
        var result = await reader.ReadAsync();
        if (result.Buffer.Length != size || !MemoryMarshal.TryGetArray(result.Buffer.First, out var segment) ||
            segment.Array is not { Length: StreamTransportConnection.ReadBufferBytes } block)
            throw new InvalidOperationException("expected a single 16 KiB receive block");
        return new Lease(reader, stream, result.Buffer.End, block);
    }

    private sealed record Lease(PipeReader Reader, MemoryStream Source, SequencePosition End, byte[] Block)
        : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            Reader.AdvanceTo(End);
            await Reader.CompleteAsync();
            Source.Dispose();
        }
    }

    private static void Ensure(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
