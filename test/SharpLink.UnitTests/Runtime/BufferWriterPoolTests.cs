using System.Linq;
using SharpLink.Client;

namespace SharpLink.UnitTests.Runtime;

public class BufferWriterPoolTests
{
    [Test]
    public void KnownFrameUsesSmallInitialStorageWithoutReducingTheNegotiatedWriteLimit()
    {
        using var pool = CreatePool(options => options.InitialCapacity = 1024);
        var writer = pool.RentForKnownFrame(4096, 25);
        Ensure(writer.Capacity >= 25 && writer.Capacity < 1024, "small frame rented a full slab");
        writer.GetSpan(4)[0] = 0x31;
        writer.Advance(4);
        _ = writer.GetSpan(2048);
        Ensure(writer.WrittenCount == 4 && writer.WrittenSpan[0] == 0x31, "scratch growth lost data");
        _ = writer.GetSpan(4092);
        AssertThrows<SharpLinkException>(() => _ = writer.GetSpan(4093));
        pool.Return(writer);
        var next = pool.Rent(4096);
        Ensure(next.Capacity >= 1024 && next.WrittenCount == 0, "normal lease reused stale size or data");
        pool.Return(next);
    }

    [Test]
    public void ConcurrentReturnsMustNotPopulateDetachedQueueAfterDispose()
    {
        const int writerCount = 256;
        var leakedWriters = 0;

        for (var iteration = 0; iteration < 500 && leakedWriters == 0; iteration++)
        {
            var pool = CreatePool(options =>
            {
                options.InitialCapacity = 16;
                options.MaxPooledWriters = writerCount;
                options.MaxRetainedCapacityBytes = 256;
            });
            var writers = new IRpcByteBufferWriter[writerCount];
            for (var index = 0; index < writers.Length; index++)
                writers[index] = pool.Rent();

            Parallel.For(0, writerCount + 1, index =>
            {
                if (index == writerCount / 2)
                    pool.Dispose();
                else
                    pool.Return(writers[index < writerCount / 2 ? index : index - 1]);
            });

            leakedWriters = pool.RetainedCountForTests;
            pool.Dispose();
        }

        Ensure(leakedWriters == 0,
            $"Dispose left {leakedWriters} writer(s) retained across shards");
    }

    [Test]
    public void ConstructorShouldRejectNullOrInvalidOptions()
    {
        AssertThrows<ArgumentNullException>(() => _ = new SharpLinkBufferWriterPool(null!));
        AssertThrows<ArgumentOutOfRangeException>(() => CreatePool(options => options.InitialCapacity = 0));
        AssertThrows<ArgumentOutOfRangeException>(() => CreatePool(options => options.MaxPooledWriters = 0));
        AssertThrows<ArgumentOutOfRangeException>(() => CreatePool(options => options.MaxRetainedCapacityBytes = 0));
        AssertThrows<ArgumentOutOfRangeException>(() => CreatePool(options =>
            options.MaxRetainedCapacityBytes = BufferWriterPoolOptions.MaximumRetainedCapacityBytes + 1));
    }

    [Test]
    public void ReturnShouldReuseBoundedWriterStorage()
    {
        var pool = CreatePool(options =>
        {
            options.InitialCapacity = 111;
            options.MaxPooledWriters = 1;
            options.MaxRetainedCapacityBytes = 1024;
        });
        var writer = pool.Rent();
        writer.GetSpan(4);
        writer.Advance(4);

        pool.Return(writer);
        AssertThrows<ObjectDisposedException>(() => _ = writer.WrittenCount);
        var rented = pool.Rent();

        Ensure(ReferenceEquals(writer, rented), "the allocation-free writer shell should be reused");
        Ensure(rented.WrittenCount == 0, "a new lease should not expose bytes from its previous use");
        Ensure(rented.Capacity >= 111, "the new array lease should honor the configured initial capacity");
        pool.Return(rented);
    }

    [Test]
    public void LargeLeaseShouldReturnStorageBeforeWriterShellIsReused()
    {
        var pool = CreatePool(options =>
        {
            options.InitialCapacity = 123;
            options.MaxPooledWriters = 1;
            options.MaxRetainedCapacityBytes = 64;
        });
        var tooLarge = pool.Rent();
        tooLarge.GetSpan(256);
        tooLarge.Advance(256);

        pool.Return(tooLarge);
        var rented = pool.Rent();

        Ensure(ReferenceEquals(tooLarge, rented), "large storage must not prevent reuse of the writer shell");
        Ensure(rented.WrittenCount == 0, "large frame bytes must not survive into the next lease");
        Ensure(rented.Capacity < 256, "the large backing array must have been returned to ArrayPool");
        pool.Return(rented);
    }

    [Test]
    public void PooledWriterShouldGrowPreserveBytesAndDisposeIdempotently()
    {
        var writer = new PooledByteBufferWriter(16);
        var first = writer.GetSpan(16);
        for (var index = 0; index < 16; index++)
            first[index] = (byte)index;
        writer.Advance(16);

        writer.GetSpan(80);
        Ensure(writer.Capacity >= 96, "growth should satisfy the requested contiguous capacity");
        for (var index = 0; index < 16; index++)
            Ensure(writer.WrittenSpan[index] == (byte)index, "growth must preserve written bytes");

        writer.Dispose();
        writer.Dispose();
        AssertThrows<ObjectDisposedException>(() => writer.GetSpan());
    }

    [Test]
    public void BoundedLeaseShouldRejectGrowthAndRemainReusable()
    {
        var pool = CreatePool(options => options.InitialCapacity = 16);
        var writer = pool.Rent(32);
        writer.GetSpan(32).Clear();
        writer.Advance(32);

        var limit = AssertThrows<SharpLinkException>(() => writer.GetSpan(1));
        Ensure(limit.Code == SharpLinkErrorCode.ResourceExhausted, "bounded writer error code");
        AssertThrows<SharpLinkException>(() => writer.Advance(1));
        pool.Return(writer);

        var reused = pool.Rent();
        reused.GetSpan(64).Clear();
        reused.Advance(64);
        Ensure(reused.WrittenCount == 64, "a later unbounded lease must not inherit the prior limit");
        pool.Return(reused);
    }

    [Test]
    [Arguments(1)]
    [Arguments(3)]
    [Arguments(7)]
    [Arguments(9)]
    [Arguments(17)]
    public void ShardedPoolShouldHonorNonPowerOfTwoCapacityAcrossShards(int maxPooledWriters)
    {
        using var pool = CreatePool(options =>
        {
            options.InitialCapacity = 32;
            options.MaxPooledWriters = maxPooledWriters;
            options.MaxRetainedCapacityBytes = 256;
        });

        var total = maxPooledWriters + 16;
        var rented = new IRpcByteBufferWriter[total];
        for (var i = 0; i < total; i++)
            rented[i] = pool.Rent();

        // Return across multiple threads to populate distinct shards.
        Parallel.For(0, total, i => pool.Return(rented[i]));

        var retained = pool.RetainedCountForTests;
        Ensure(retained > 0 && retained <= maxPooledWriters,
            $"expected 1 <= retained <= {maxPooledWriters}, observed {retained}");

        // Rent all retained instances back and verify every returned instance is distinct and clean.
        var active = new HashSet<object>(ReferenceEqualityComparer.Instance);
        var reRented = new IRpcByteBufferWriter[maxPooledWriters];
        for (var i = 0; i < maxPooledWriters; i++)
        {
            var writer = pool.Rent();
            Ensure(active.Add(writer), "sharded pool returned duplicate active writer instance");
            Ensure(writer.WrittenCount == 0, "reused writer must start empty");
            reRented[i] = writer;
        }
        foreach (var writer in reRented)
            pool.Return(writer);
        pool.Dispose();
        Ensure(pool.RetainedCountForTests == 0, "Dispose must drain all shards");
    }

    [Test]
    public void ShardedPoolShouldSupportCrossThreadStealingWithoutDoubleRent()
    {
        using var pool = CreatePool(options =>
        {
            options.InitialCapacity = 32;
            options.MaxPooledWriters = 32;
            options.MaxRetainedCapacityBytes = 256;
        });

        // Populate shards from dedicated producer threads, then steal concurrently from distinct consumer threads.
        var active = new System.Collections.Concurrent.ConcurrentDictionary<object, int>(
            ReferenceEqualityComparer.Instance);
        using var barrier = new Barrier(8);
        var errors = new System.Collections.Concurrent.ConcurrentQueue<Exception>();

        var threads = Enumerable.Range(0, 8).Select(workerId => new Thread(() =>
        {
            try
            {
                barrier.SignalAndWait(TimeSpan.FromSeconds(5));
                for (var iter = 0; iter < 500; iter++)
                {
                    var w1 = pool.Rent();
                    var w2 = pool.Rent();
                    if (!active.TryAdd(w1, workerId))
                        throw new InvalidOperationException("double-rent detected for w1");
                    if (!active.TryAdd(w2, workerId))
                        throw new InvalidOperationException("double-rent detected for w2");

                    w1.GetSpan(4)[0] = (byte)(workerId + 1);
                    w1.Advance(4);
                    w2.GetSpan(4)[0] = (byte)(workerId + 17);
                    w2.Advance(4);

                    if (w1.WrittenSpan[0] != (byte)(workerId + 1) || w2.WrittenSpan[0] != (byte)(workerId + 17))
                        throw new InvalidOperationException("writer buffer corrupted during concurrent use");

                    active.TryRemove(w1, out _);
                    active.TryRemove(w2, out _);
                    pool.Return(w1);
                    pool.Return(w2);
                }
            }
            catch (Exception ex)
            {
                errors.Enqueue(ex);
            }
        })
        {
            IsBackground = true
        }).ToArray();

        foreach (var t in threads) t.Start();
        foreach (var t in threads) Ensure(t.Join(TimeSpan.FromSeconds(15)), "worker timed out");
        if (!errors.IsEmpty)
            throw new AggregateException("Sharded pool concurrent steal errors", errors);
        Ensure(pool.RetainedCountForTests <= 32,
            $"retained count exceeded MaxPooledWriters: {pool.RetainedCountForTests}");
        pool.Dispose();
        Ensure(pool.RetainedCountForTests == 0, "Dispose must clear all shards after contention");
    }

    [Test]
    public async Task PendingRequestTableShardedPoolsShouldSurviveMultiThreadBurstWithoutDoubleRent()
    {
        using var table = PendingRequestTableTestFixture.Create(capacity: 8192);
        var activeOps = new System.Collections.Concurrent.ConcurrentDictionary<object, int>(
            ReferenceEqualityComparer.Instance);
        var errors = new System.Collections.Concurrent.ConcurrentQueue<Exception>();

        // Exercise >4096 operations across 8 threads to hit both fast-slots, shard stealing, and the 4096 retention cap.
        var workers = Enumerable.Range(0, 8).Select(workerId => Task.Run(async () =>
        {
            try
            {
                var payload = new byte[4];
                System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(payload, workerId);
                for (var iter = 0; iter < 600; iter++)
                {
                    var op = table.Rent(Int32Codec.Instance, out var id);
                    if (!activeOps.TryAdd(op, workerId))
                        throw new InvalidOperationException("double-rent detected in RpcOperationPool");
                    var seq = new System.Buffers.ReadOnlySequence<byte>(payload);
                    if (!table.Dispatch(id, ref seq))
                        throw new InvalidOperationException("expected pending call dispatch to succeed");
                    // Remove before GetResult(), which returns the operation to RpcOperationPool.
                    activeOps.TryRemove(op, out _);
                    var result = await op.AsValueTask().ConfigureAwait(false);
                    if (result != workerId)
                        throw new InvalidOperationException($"mismatched result: expected {workerId}, got {result}");
                }
            }
            catch (Exception ex)
            {
                errors.Enqueue(ex);
            }
        })).ToArray();

        await Task.WhenAll(workers).WaitAsync(TimeSpan.FromSeconds(15));
        if (!errors.IsEmpty)
            throw new AggregateException("PendingRequestTable sharded pool burst errors", errors);

        // Also burst >4096 simultaneous rentals to exercise the sharded pool retention cap (4096).
        const int capBurst = 4200;
        var burstOps = new RpcRequestOperation<int>[capBurst];
        var burstIds = new long[capBurst];
        var burstSet = new HashSet<object>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < capBurst; i++)
        {
            burstOps[i] = table.Rent(Int32Codec.Instance, out burstIds[i]);
            Ensure(burstSet.Add(burstOps[i]), "simultaneous burst produced duplicate RpcRequestOperation");
        }
        var payloadBytes = new byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(payloadBytes, 77);
        for (var i = 0; i < capBurst; i++)
        {
            var seq = new System.Buffers.ReadOnlySequence<byte>(payloadBytes);
            Ensure(table.Dispatch(burstIds[i], ref seq), "burst dispatch should succeed");
            Ensure(await burstOps[i].AsValueTask().ConfigureAwait(false) == 77, "burst result mismatch");
        }
        Ensure(table.ActiveCount == 0, $"expected 0 active pending calls, observed {table.ActiveCount}");
    }

    private static SharpLinkBufferWriterPool CreatePool(Action<BufferWriterPoolOptions> configure)
    {
        var options = new BufferWriterPoolOptions();
        configure(options);
        return new SharpLinkBufferWriterPool(options);
    }

    private static TException AssertThrows<TException>(Action action) where TException : Exception
    {
        try
        {
            action();
            throw new Exception($"expected {typeof(TException).Name}");
        }
        catch (TException exception)
        {
            return exception;
        }
    }

    private static void Ensure(bool condition, string message)
    {
        if (!condition)
            throw new Exception(message);
    }
}
