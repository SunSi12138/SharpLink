// This exact source is compiled twice in isolated exports. Only endpoint construction differs.
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SharpLink.Abstractions;
using SharpLink.Client;
using SharpLink.Runtime;
using SharpLink.Sdk;
using SharpLink.Server;

namespace SharpLink.Performance;

[RpcContract]
public interface IPairedWorkload : IService
{
    [NonCancellable] ValueTask<byte[]> EchoAsync(byte[] request);
    [NonCancellable] ValueTask<byte[]> BounceAsync(byte[] request);
    IAsyncEnumerable<int> OutputAsync(int id, CancellationToken token);
    IAsyncEnumerable<int> DuplexAsync(int id, IAsyncEnumerable<int> items, CancellationToken token);
}

[RpcService]
public sealed class PairedService : IPairedWorkload
{
    internal int[] Seen = [];
    internal IPairedWorkload? Callback;

    public ValueTask<byte[]> EchoAsync(byte[] request)
    {
        Record(BinaryPrimitives.ReadInt32LittleEndian(request));
        return ValueTask.FromResult(request);
    }

    public ValueTask<byte[]> BounceAsync(byte[] request) => Callback!.EchoAsync(request);

    public async IAsyncEnumerable<int> OutputAsync(int id, [EnumeratorCancellation] CancellationToken token)
    {
        Record(id);
        await Task.Yield();
        for (var i = 0; i < 16; ++i)
        {
            token.ThrowIfCancellationRequested();
            yield return id * 16 + i;
        }
    }

    public async IAsyncEnumerable<int> DuplexAsync(int id, IAsyncEnumerable<int> items,
        [EnumeratorCancellation] CancellationToken token)
    {
        Record(id);
        await foreach (var item in items.WithCancellation(token)) yield return item;
    }

    private void Record(int id)
    {
        if (Interlocked.Increment(ref Seen[id]) != 1) throw new InvalidOperationException("Duplicate invocation.");
    }
}

internal static class Workload
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    public static async Task Main(string[] args)
    {
        var shape = args[0];
        var workers = int.Parse(args[1]);
        var operations = int.Parse(args[2]);
        var rate = int.Parse(args[3]);
        var idle = shape == "idle";
        var sessions = idle ? workers : 1;
        var service = new PairedService();
        var clients = new List<IAsyncDisposable>();
        var contexts = new HashSet<object>(ReferenceEqualityComparer.Instance);
        var reverse = new PairedService();
        RpcProxy<IPairedWorkload>? proxy = null;
        IPairedWorkload? backward = null;
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(12));
        var ct = timeout.Token;
        using var process = Process.GetCurrentProcess();
        var launched = Stopwatch.GetTimestamp();
#if BASELINE
        var builder = SharpLinkServerBuilder.Create().ReplaceService<IPairedWorkload>(service)
            .UseTcp(0, IPAddress.Loopback);
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = builder.Build();
        // The 3.3.0 server has no public context property. Fail if its identity cannot be read.
        contexts.Add(server.GetType().GetField("_runtimeContext",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)?.GetValue(server)
            ?? throw new InvalidOperationException("Cannot identify server context."));
#else
        var limits = new NodeLimits
        {
            MaxSessions = Math.Max(256, sessions),
            MaxCallsPerIdentity = 256,
            MaxPayloadBytes = shape == "queue" ? 4096 : 4 * 1024 * 1024,
            SendBytes = shape == "queue" ? 16384 : 8 * 1024 * 1024,
            ControlReserve = shape == "queue" ? 2048 : 65536,
            ResponseReserve = shape == "queue" ? 4096 : 131072,
            ReceiveBytes = 8 * 1024 * 1024
        };
        await using var server = SharpLinkNode.CreateBuilder().ListenTcp("tcp", IPAddress.Loopback, 0)
            .AllowAnonymous("tcp").UseLimits(limits).Build();
        await using var registration = await server.CreateServiceAsync<IPairedWorkload>(service, Expose.On("tcp"), ct);
        contexts.Add(server.RuntimeContext);
#endif
        await server.StartAsync(ct);
#if !BASELINE
        var port = ((IPEndPoint)server.GetLocalEndPoint("tcp")!).Port;
#endif
        var emptyRss = Resident();
        try
        {
            for (var i = 0; i < sessions; i++)
            {
#if BASELINE
                var client = SharpClientBuilder.Create().UseTcp("127.0.0.1", port)
                    .UseConnectionPool(o => { o.MinConnections = 1; o.MaxConnections = 1; })
                    .UseRequestTimeout(Timeout).Build();
                clients.Add(client);
                await client.ConnectAsync(ct);
                contexts.Add(client.RuntimeContext);
                proxy = client.CreateProxy<IPairedWorkload>();
#else
                var client = SharpLinkNode.CreateBuilder().DialTcp("tcp", "127.0.0.1", port)
                    .AllowAnonymous("tcp").UseLimits(limits).Build();
                clients.Add(client);
                contexts.Add(client.RuntimeContext);
                if (shape is "callback" or "bidi")
                    await client.CreateServiceAsync<IPairedWorkload>(reverse, Expose.On("tcp"), ct);
                await client.StartAsync(ct);
                var peer = await client.ConnectAsync("tcp", ct);
                proxy = peer.CreateProxy<IPairedWorkload>();
#endif
                await proxy.PrepareAsync(Timeout, ct);
            }
#if !BASELINE
            if (shape is "callback" or "bidi")
            {
                var other = server.Peers.Sessions.Single().CreateProxy<IPairedWorkload>();
                await other.PrepareAsync(Timeout, ct);
                backward = service.Callback = other.Service;
                reverse.Callback = proxy!.Service;
            }
#endif
            var connectTicks = Stopwatch.GetTimestamp() - launched;
            if (idle) await Task.Delay(1000, ct);
            var readyRss = Resident();
            var frequency = Stopwatch.Frequency;
            var warmup = idle ? 0 : Math.Max(16, workers * 2);
            var buffers = idle ? Array.Empty<byte[]>() :
                Enumerable.Range(0, workers).Select(i =>
                {
                    var payload = new byte[shape == "bulk" ? 1048576 : 256];
                    new Random(i).NextBytes(payload);
                    return payload;
                }).ToArray();
            var warm = new long[warmup];
            var samples = new long[operations];
            if (!idle) await Window(warm, 0);
            var beforeCpu = process.TotalProcessorTime;
            var beforeBytes = GC.GetTotalAllocatedBytes(true);
            var elapsedTicks = idle ? 0 : await Window(samples, rate);
            var allocated = GC.GetTotalAllocatedBytes(true) - beforeBytes;
            var cpuMs = (process.TotalProcessorTime - beforeCpu).TotalMilliseconds;
            process.Refresh();
            var rss = process.WorkingSet64;
            var missed = service.Seen.Count(x => x != 1) +
                (shape == "callback" ? reverse.Seen.Count(x => x != 1) : 0);
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                shape, workers, operations, rate, sessions, runtime = Environment.Version.ToString(),
                serverGC = GCSettings.IsServerGC, cores = Environment.ProcessorCount, frequency,
                connectTicks, warm, samples, elapsedTicks, cpuMs, allocated, emptyRss, readyRss, rss,
                contextCount = contexts.Count, errors = missed
            }));

            async Task<long> Window(long[] times, int target)
            {
                service.Seen = new int[times.Length];
                reverse.Seen = new int[times.Length];
                var next = -1;
                var start = Stopwatch.GetTimestamp();
                await Task.WhenAll(Enumerable.Range(0, workers).Select(Run));
                return Stopwatch.GetTimestamp() - start;

                async Task Run(int slot)
                {
                    await Task.Yield();
                    var request = buffers[slot];
                    var rpc = proxy!.Service;
                    while (Interlocked.Increment(ref next) is var id && id < times.Length)
                    {
                        BinaryPrimitives.WriteInt32LittleEndian(request, id);
                        var sent = target > 0 ? start + id * frequency / target : Stopwatch.GetTimestamp();
                        while (target > 0 && Stopwatch.GetTimestamp() < sent)
                        {
                            var remaining = sent - Stopwatch.GetTimestamp();
                            if (remaining > frequency / 500) await Task.Delay(1, ct);
                            else await Task.Yield();
                        }
                        if (shape is "output" or "slow" or "duplex")
                        {
                            int n = shape == "duplex" ? 128 : 16;
                            int index = 0;
                            var stream = shape == "duplex" ? rpc.DuplexAsync(id, Source(id), ct) : rpc.OutputAsync(id, ct);
                            await foreach (var value in stream.WithCancellation(ct))
                            {
                                if (value != id * n + index++) throw new InvalidOperationException("Stream order mismatch.");
                                if (shape == "slow") await Task.Delay(1, ct);
                            }
                            if (index != n) throw new InvalidOperationException("Stream truncated.");
                        }
                        else if (shape == "callback")
                        {
                            var replies = await Task.WhenAll(rpc.BounceAsync(request).AsTask(),
                                backward!.BounceAsync(request).AsTask());
                            Check(request, replies[0]);
                            Check(request, replies[1]);
                        }
                        else Check(request, await rpc.EchoAsync(request));
                        times[id] = Stopwatch.GetTimestamp() - sent;
                    }
                }
            }
        }
        finally
        {
            foreach (var client in clients) await client.DisposeAsync();
        }

        long Resident()
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            process.Refresh();
            return process.WorkingSet64;
        }
    }

    private static void Check(byte[] sent, byte[] received)
    {
        if (!sent.AsSpan().SequenceEqual(received)) throw new InvalidOperationException("Echo mismatch.");
    }

    private static async IAsyncEnumerable<int> Source(int id)
    {
        await Task.Yield();
        for (var i = 0; i < 128; ++i) yield return id * 128 + i;
    }
}
