// This exact source is compiled twice in isolated exports. Only endpoint construction differs.
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Reflection;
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
    internal int[] Bounced = [];
    internal IPairedWorkload? Callback { get; set; }

    public ValueTask<byte[]> EchoAsync(byte[] request)
    {
        Record(BinaryPrimitives.ReadInt32LittleEndian(request));
        return ValueTask.FromResult(request);
    }

    public ValueTask<byte[]> BounceAsync(byte[] request)
    {
        if (Interlocked.Increment(ref Bounced[BinaryPrimitives.ReadInt32LittleEndian(request)]) != 1)
            throw new InvalidOperationException("Duplicate callback.");
        return Callback!.EchoAsync(request);
    }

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
        var requested = idle ? workers : 1;
        var service = new PairedService();
        var contexts = new HashSet<object>(ReferenceEqualityComparer.Instance);
        var reverse = new PairedService();
        IPairedWorkload? backward = null;
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(12));
        var ct = timeout.Token;
        if (shape == "idle-client")
        {
            await IdleClient(workers, operations, ct);
            return;
        }
        using var process = Process.GetCurrentProcess();
        var launched = Stopwatch.GetTimestamp();
#if BASELINE
        var builder = SharpLinkServerBuilder.Create().ReplaceService<IPairedWorkload>(service)
            .UseConnectionAdmission(o => o.MaxConcurrentConnections = Math.Max(1024, requested))
            .UseTcp(0, IPAddress.Loopback);
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = builder.Build();
        // Anonymous v3 peers are excluded from GetVersionPeers. Read the actual registry.
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        object ReadField(string name) => server.GetType().GetField(name, flags)?.GetValue(server)
            ?? throw new InvalidOperationException($"Cannot identify v3 server field {name}.");
        contexts.Add(ReadField("_runtimeContext"));
        var registry = ReadField("_connectionRegistry");
        int CountSessions() => (int)(registry.GetType().GetProperty("Count", flags)?.GetValue(registry)
            ?? throw new InvalidOperationException("Cannot count v3 sessions."));
#else
        var limits = new NodeLimits
        {
            MaxSessions = Math.Max(1024, requested),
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
        int CountSessions() => server.Peers.Sessions.Count;
#endif
        await server.StartAsync(ct);
#if !BASELINE
        var port = ((IPEndPoint)server.GetLocalEndPoint("tcp")!).Port;
#endif
        var serverVersion = VersionOf(server);
        var emptyRss = Resident();
        var frequency = Stopwatch.Frequency;
        if (idle)
        {
            // One listener and one dialer process keep 10k loopback sessions below
            // the per-process file descriptor ceiling. Both run this exact binary.
            var info = new ProcessStartInfo("dotnet")
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                UseShellExecute = false,
                ArgumentList = { typeof(Workload).Assembly.Location, "idle-client",
                    requested.ToString(), port.ToString(), "0" }
            };
            using var child = Process.Start(info) ?? throw new InvalidOperationException("Idle client startup failed.");
            try
            {
                var line = await child.StandardOutput.ReadLineAsync(ct) ?? throw new Exception("Idle client failed.");
                var reader = JsonSerializer.Deserialize<IdleReceipt>(line) ?? throw new Exception("No idle receipt.");
                var serverReadyRss = Resident();
                var sessions = CountSessions();
                if (sessions != requested || reader.Sessions != requested || reader.Version != serverVersion)
                    throw new Exception("Idle endpoint mismatch.");
                await child.StandardInput.WriteLineAsync("stop");
                await child.WaitForExitAsync(ct);
                if (child.ExitCode != 0) throw new Exception("Idle client cleanup failed.");
                Console.WriteLine(JsonSerializer.Serialize(new
                {
                    shape, workers, operations, rate, sessions, runtime = Environment.Version.ToString(),
                    serverVersion, clientVersion = reader.Version, clientSessions = reader.Sessions,
                    serverGC = GCSettings.IsServerGC, cores = Environment.ProcessorCount, frequency,
                    connectTicks = reader.ReadyAt - launched, warm = Array.Empty<long>(), samples = Array.Empty<long>(),
                    idleClient = reader, serverEmptyRss = emptyRss, serverReadyRss,
                    emptyRss = emptyRss + reader.EmptyRss, readyRss = serverReadyRss + reader.ReadyRss,
                    rss = serverReadyRss + reader.ReadyRss, contextCount = contexts.Count + reader.Contexts, errors = 0
                }));
            }
            finally
            {
                if (!child.HasExited)
                {
                    child.Kill();
                    await child.WaitForExitAsync();
                }
            }
            return;
        }
#if BASELINE
        await using var client = SharpClientBuilder.Create().UseTcp("127.0.0.1", port)
            .UseConnectionPool(o => { o.MinConnections = 1; o.MaxConnections = 1; })
            .UseRequestTimeout(Timeout).Build();
        await client.ConnectAsync(ct);
        contexts.Add(client.RuntimeContext);
        var proxy = client.CreateProxy<IPairedWorkload>();
        int CountClientSessions() => client.GetVersionConnections().Count;
#else
        var dialer = SharpLinkNode.CreateBuilder().DialTcp("tcp", "127.0.0.1", port)
            .AllowAnonymous("tcp").UseLimits(limits);
        if (shape is not ("callback" or "bidi")) dialer.OutboundOnly("tcp");
        await using var client = dialer.Build();
        contexts.Add(client.RuntimeContext);
        if (shape is "callback" or "bidi")
            await client.CreateServiceAsync<IPairedWorkload>(reverse, Expose.On("tcp"), ct);
        await client.StartAsync(ct);
        var peer = await client.ConnectAsync("tcp", ct);
        var proxy = peer.CreateProxy<IPairedWorkload>();
        int CountClientSessions() => client.Peers.Sessions.Count;
#endif
        await proxy.PrepareAsync(Timeout, ct);
#if !BASELINE
        if (shape is "callback" or "bidi")
        {
            var other = server.Peers.Sessions.Single().CreateProxy<IPairedWorkload>();
            await other.PrepareAsync(Timeout, ct);
            backward = service.Callback = other.Service;
            reverse.Callback = proxy.Service;
        }
#endif
        var connectTicks = Stopwatch.GetTimestamp() - launched;
        var readyRss = Resident();
        var warmup = Math.Max(16, workers * 2);
        var buffers = Enumerable.Range(0, workers).Select(i =>
            {
                var payload = new byte[shape == "bulk" ? 1048576 : 256];
                new Random(i).NextBytes(payload);
                return payload;
            }).ToArray();
        var warm = new long[warmup];
        var samples = new long[operations];
        var first = new long[1];
        await Window(first, 0);
        await Window(warm, 0);
        var beforeCpu = process.TotalProcessorTime;
        var beforeBytes = GC.GetTotalAllocatedBytes(true);
        var elapsedTicks = await Window(samples, rate);
        var allocated = GC.GetTotalAllocatedBytes(true) - beforeBytes;
        var cpuMs = (process.TotalProcessorTime - beforeCpu).TotalMilliseconds;
        process.Refresh();
        var rss = process.WorkingSet64;
        var live = CountSessions();
        var clientSessions = CountClientSessions();
        if (live != requested || clientSessions != requested) throw new Exception("Live endpoint count changed.");
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            shape, workers, operations, rate, sessions = live, clientSessions, runtime = Environment.Version.ToString(),
            clientVersion = VersionOf(client), serverVersion, firstCallTicks = first[0],
            serverGC = GCSettings.IsServerGC, cores = Environment.ProcessorCount, frequency,
            connectTicks, warm, samples, elapsedTicks, cpuMs, allocated, emptyRss, readyRss, rss,
            contextCount = contexts.Count, errors = 0
        }));

        async Task<long> Window(long[] times, int target)
        {
            service.Seen = new int[times.Length];
            reverse.Seen = new int[times.Length];
            if (shape == "callback")
            {
                service.Bounced = new int[times.Length];
                reverse.Bounced = new int[times.Length];
            }
            var next = -1;
            var start = Stopwatch.GetTimestamp();
            await Task.WhenAll(Enumerable.Range(0, Math.Min(workers, times.Length)).Select(Run));
            var elapsed = Stopwatch.GetTimestamp() - start;
            if (service.Seen.Any(x => x != 1) || (shape == "callback" &&
                (reverse.Seen.Any(x => x != 1) || service.Bounced.Any(x => x != 1) ||
                 reverse.Bounced.Any(x => x != 1))))
                throw new InvalidOperationException("Missing delivery.");
            return elapsed;

            async Task Run(int slot)
            {
                await Task.Yield();
                var request = buffers[slot];
                var rpc = proxy.Service;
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

    private static string VersionOf(object endpoint) => endpoint.GetType().Assembly.GetName().Version!.ToString(3);

    private static long Resident()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        using var process = Process.GetCurrentProcess();
        return process.WorkingSet64;
    }

    private sealed record IdleReceipt(int Sessions, int Contexts, long EmptyRss, long ReadyRss,
        long ReadyAt, string Version);

    private static async Task IdleClient(int requested, int port, CancellationToken ct)
    {
        var empty = Resident();
        var contexts = new HashSet<object>(ReferenceEqualityComparer.Instance);
#if BASELINE
        var clients = new List<ISharpLinkClient>();
        try
        {
            // Use the minimum number of v3 pools. A single v3 endpoint has a hard 64-connection limit.
            for (int remaining = requested; remaining > 0;)
            {
                var count = Math.Min(remaining, SharpLinkConnectionPoolOptions.MaximumConnections);
                var client = SharpClientBuilder.Create().UseTcp("127.0.0.1", port)
                    .UseConnectionPool(o => { o.MinConnections = count; o.MaxConnections = count; })
                    .UseRequestTimeout(Timeout).Build();
                clients.Add(client);
                contexts.Add(client.RuntimeContext);
                await client.ConnectAsync(ct);
                var proxy = client.CreateProxy<IPairedWorkload>(new RpcProxyOptions { BalancePreparedEndpoints = true });
                await proxy.PrepareAsync(Timeout, ct);
                remaining -= count;
            }
            await Capture(() => clients.Sum(c => c.GetVersionConnections().Count), VersionOf(clients[0]));
        }
        finally
        {
            foreach (var client in clients) await client.DisposeAsync();
        }
#else
        await using var node = SharpLinkNode.CreateBuilder().DialTcp("tcp", "127.0.0.1", port)
            .AllowAnonymous("tcp").OutboundOnly("tcp").UseLimits(new NodeLimits
            {
                MaxSessions = Math.Max(requested, 1024), MaxPayloadBytes = 4 * 1024 * 1024
            }).Build();
        contexts.Add(node.RuntimeContext);
        await node.StartAsync(ct);
        for (var i = 0; i < requested; ++i)
        {
            var peer = await node.OpenSessionAsync("tcp", ct);
            await peer.CreateProxy<IPairedWorkload>().PrepareAsync(Timeout, ct);
        }
        await Capture(() => node.Peers.Sessions.Count, VersionOf(node));
#endif
        async Task Capture(Func<int> count, string version)
        {
            var ready = Stopwatch.GetTimestamp();
            await Task.Delay(1000, ct);
            var rss = Resident();
            var live = count();
            if (live != requested) throw new Exception($"Only {live} of {requested} sessions remain active.");
            Console.WriteLine(JsonSerializer.Serialize(new IdleReceipt(live, contexts.Count, empty, rss, ready, version)));
            if (await Console.In.ReadLineAsync(ct) != "stop" || count() != requested)
                throw new Exception("Idle session set changed during measurement.");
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
