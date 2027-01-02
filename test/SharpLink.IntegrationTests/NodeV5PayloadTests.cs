using System.IO.Pipelines;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    private sealed class CountingPayloadPool : IRpcBufferWriterPool
    {
        internal int Returns;
        public IRpcByteBufferWriter Rent() => throw new NotSupportedException();
        public IRpcByteBufferWriter Rent(int maxWrittenBytes) => new PooledByteBufferWriter(maxWrittenBytes);
        public void Return(IRpcByteBufferWriter writer)
        {
            writer.Dispose();
            Interlocked.Increment(ref Returns);
        }
    }

    [Test]
    public async Task WriterHoldsSplitPayloadUntilFlushAndReleasesAllPathsExactlyOnce()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var clock = new ManualTimeProvider();
        var limits = new NodeLimits { SendTimeout = TimeSpan.FromSeconds(1) };
        var pipe = new Pipe(new PipeOptions(pauseWriterThreshold: 1, resumeWriterThreshold: 1));
        const int size = PeerPayload.Threshold;
        var writer = new PeerWriter(pipe.Writer, limits, size + 18, clock);
        var pool = new CountingPayloadPool();
        Task Enqueue(int id, CancellationToken token = default, int prefix = 18)
        {
            var buffer = pool.Rent(size);
            buffer.GetSpan(size)[..size].Fill((byte)id);
            buffer.Advance(size);
            using var owner = new PeerPayload(pool, buffer);
            return writer.Send(new(PeerOp.Request, 0, id, new byte[prefix], owner), token);
        }

        await ExpectAsync<SharpLinkException>(() => Enqueue(1, prefix: 19),
            e => e.Code == SharpLinkErrorCode.ResourceExhausted);
        var withdrawn = Enqueue(2, new CancellationToken(true));
        var sent = Enqueue(3);
        var timeout = Enqueue(4);
        var discarded = Enqueue(5);
        Check(pool.Returns == 1 && writer.ResidentBytes == 4 * (size + 34), "Tail capacity was not charged.");
        var pump = writer.RunAsync(ct);
        await ExpectAsync<OperationCanceledException>(() => withdrawn.WaitAsync(ct), _ => true);
        var read = await pipe.Reader.ReadAsync(ct);
        var bytes = read.Buffer.ToArray();
        Check(bytes.Length == size + 34 && BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(4)) == size + 18 &&
            !bytes.AsSpan(34).ContainsAnyExcept((byte)3) && pool.Returns == 2, "Incorrect prefix or early return.");
        pipe.Reader.AdvanceTo(read.Buffer.End);
        await sent.WaitAsync(ct);
        read = await pipe.Reader.ReadAsync(ct);
        Check(pool.Returns == 3 && writer.ResidentBytes == 2 * (size + 34), "Write lease did not follow flush.");
        while (!clock.HasActiveTimerAt(clock.GetTimestamp() + limits.SendTimeout.Ticks)) await Task.Delay(1, ct);
        clock.Advance(limits.SendTimeout);
        await ExpectAsync<RpcDeliveryException>(() => timeout.WaitAsync(ct), e => e.OutcomeUnknown);
        await ExpectAsync<RpcDeliveryException>(() => discarded.WaitAsync(ct), e => !e.OutcomeUnknown);
        await ExpectAsync<OperationCanceledException>(() => pump.WaitAsync(ct), _ => !ct.IsCancellationRequested);
        Check(pool.Returns == 5 && writer.ResidentBytes == 0, "A queued or submitted tail leaked.");
        pipe.Reader.AdvanceTo(read.Buffer.End);
        await pipe.Reader.CompleteAsync();
        await pipe.Writer.CompleteAsync();
    }

    [Test]
    public async Task LargeRequestAndResponseRetainDistinctBytesAcrossConcurrentCalls()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = guard.Token;
        var pipe = "n5-payload-" + Guid.NewGuid().ToString("N");
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("in", pipe).AllowAnonymous("in").Build();
        await using var service = await server.CreateServiceAsync<ICompressionService>(new CompressionService(), Expose.On("in"), ct);
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("out", pipe).AllowAnonymous("out").Build();
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var session = await client.OpenSessionAsync("out", ct);
        var echo = session.GetProxy<ICompressionService>();
        await Task.WhenAll(Enumerable.Range(0, 4).Select(async worker =>
        {
            var random = new Random(worker);
            var payload = new byte[256 * 1024 + worker];
            for (int i = 0; i < 16; ++i)
            {
                random.NextBytes(payload);
                var copy = await echo.EchoBytesAsync(payload).AsTask().WaitAsync(ct);
                Check(payload.AsSpan().SequenceEqual(copy), "Pooled data was reused before the write completed.");
            }
        }));
    }
}
