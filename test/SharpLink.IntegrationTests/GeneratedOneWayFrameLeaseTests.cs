using System.Threading.Channels;

namespace SharpLink.IntegrationTests;

[RpcContract]
public interface IOneWayFrameLeaseProbe : IService
{
    [Oneway, NonCancellable]
    ValueTask Send32Async(long a, long b, long c, long d);

    [Oneway, NonCancellable]
    ValueTask Send33Async(long a, long b, long c, long d, byte extra);
}

public sealed class GeneratedOneWayFrameLeaseTests
{
    [Test]
    [NotInParallel]
    public async Task GeneratedProxyUsesTheSmallSlabThrough32BytesAndReusesLargeStorage()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var receiver = new Receiver();
        var builder = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .UseHeartbeat(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2))
            .ReplaceService<IOneWayFrameLeaseProbe>(receiver);
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = builder.Build();
        await server.StartAsync(ct);
        await using var client = SharpLinkClientBuilder.Create().DisableRequestTimeout()
            .UseHeartbeat(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2))
            .UseBufferWriterPool(options => options.MaxPooledWriters = 1)
            .UseTcp(IPAddress.Loopback.ToString(), port).Build();
        await client.ConnectAsync(ct);
        var proxy = await client.PrepareTestServiceAsync<IOneWayFrameLeaseProbe>();
        var pool = (SharpLinkBufferWriterPool)client.RuntimeContext.Buffers;
        var channel = client.CreateContractChannel(client.GetLocalContract<IOneWayFrameLeaseProbe>());
        await channel.PrepareAsync(TimeSpan.FromSeconds(5), ct);
        var loaded = SharpLinkAssemblyManifestLoader.TryLoad(typeof(IOneWayFrameLeaseProbe).Assembly, out var manifest);
        if (!loaded.Succeeded) throw new InvalidOperationException("Missing test manifest.");
        var contract = manifest!.Contracts.Single(c => c.ContractType == typeof(IOneWayFrameLeaseProbe));
        var manual = (IOneWayFrameLeaseProbe)contract.ProxyFactory(channel, channel.RuntimeContext.Codecs);

        // Hold the preparation writer and then the first request writer outside
        // the single-slot pool so both boundary cases start with a fresh lease.
        using var preparation = await TakeReturnedWriterAsync();
        await proxy.Send32Async(1, 2, 3, 4).AsTask().WaitAsync(ct);
        using var small = await InspectAsync((1, 2, 3, 4, 0));
        if (small.Capacity != 64)
            throw new InvalidOperationException($"32-byte request rented {small.Capacity} bytes.");

        await proxy.Send33Async(5, 6, 7, 8, 9).AsTask().WaitAsync(ct);
        var large = await InspectAsync((5, 6, 7, 8, 9));
        if (large.Capacity < pool.InitialCapacity)
            throw new InvalidOperationException($"33-byte request rented {large.Capacity} bytes.");
        var storage = large.GetMemory(1);
        pool.Return(large);

        await proxy.Send32Async(10, 11, 12, 13).AsTask().WaitAsync(ct);
        using var reused = await InspectAsync((10, 11, 12, 13, 0));
        if (!ReferenceEquals(large, reused) || !storage.Equals(reused.GetMemory(1)))
            throw new InvalidOperationException("The small request must reuse the retained writer and its large array.");

        // The same generated codec on a public channel must keep normal rent semantics.
        await manual.Send32Async(14, 15, 16, 17).AsTask().WaitAsync(ct);
        using var ordinary = await InspectAsync((14, 15, 16, 17, 0));
        if (ordinary.Capacity < pool.InitialCapacity)
            throw new InvalidOperationException("A manual channel must ignore the generated sizing capability.");

        async Task<IRpcByteBufferWriter> InspectAsync((long, long, long, long, byte) expected)
        {
            if (await receiver.Messages.Reader.ReadAsync(ct) != expected)
                throw new InvalidOperationException("The peer received an incorrect generated request.");
            return await TakeReturnedWriterAsync();
        }

        async Task<IRpcByteBufferWriter> TakeReturnedWriterAsync()
        {
            while (pool.RetainedCountForTests == 0)
                await Task.Delay(1, ct);
            // A normal Rent would grow a small lease before we could observe it.
            return pool.RentForKnownFrame(int.MaxValue, 1);
        }
    }

    private sealed class Receiver : IOneWayFrameLeaseProbe
    {
        internal readonly Channel<(long, long, long, long, byte)> Messages =
            Channel.CreateUnbounded<(long, long, long, long, byte)>();

        public ValueTask Send32Async(long a, long b, long c, long d)
            => Messages.Writer.WriteAsync((a, b, c, d, 0));

        public ValueTask Send33Async(long a, long b, long c, long d, byte extra)
            => Messages.Writer.WriteAsync((a, b, c, d, extra));
    }
}
