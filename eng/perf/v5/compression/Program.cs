using System.Diagnostics;
using System.IO.Pipelines;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using SharpLink.Abstractions;
using SharpLink.Compression.Zstd;
using SharpLink.Runtime;
using SharpLink.Sdk;

namespace SharpLink.CompressionProbe;

[RpcContract]
public interface IMeasure : IService
{
    ValueTask<byte[]> Echo(byte[] value, CancellationToken token);
}

[RpcService]
public sealed class Measure : IMeasure
{
    public ValueTask<byte[]> Echo(byte[] value, CancellationToken token) => ValueTask.FromResult(value);
}

// Count actual protocol bytes submitted to both transport writers, including the
// frame header and encoding selector. Exclude handshake, control and warmup.
internal sealed class Counter
{
    internal long Bytes;
    internal sealed class Writer(PipeWriter output, Counter counter) : PipeWriter
    {
        public override void Advance(int bytes)
        {
            output.Advance(bytes);
            Interlocked.Add(ref counter.Bytes, bytes);
        }

        public override Span<byte> GetSpan(int sizeHint = 0) => output.GetSpan(sizeHint);
        public override Memory<byte> GetMemory(int sizeHint = 0) => output.GetMemory(sizeHint);
        public override void CancelPendingFlush() => output.CancelPendingFlush();
        public override void Complete(Exception? exception = null) => output.Complete(exception);
        public override ValueTask<FlushResult> FlushAsync(CancellationToken cancellationToken = default)
            => output.FlushAsync(cancellationToken);
    }

    private sealed class Connection(ITransportConnection inner, Counter counter) : ITransportConnection
    {
        public string Id => inner.Id;
        public PipeReader Input => inner.Input;
        public PipeWriter Output { get; } = new Writer(inner.Output, counter);
        public EndPoint? LocalEndPoint => inner.LocalEndPoint;
        public EndPoint? RemoteEndPoint => inner.RemoteEndPoint;
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    internal sealed class Listener(IServerTransportListener inner, Counter counter) : IServerTransportListener
    {
        public EndPoint? LocalEndPoint => inner.LocalEndPoint;
        public async ValueTask<ITransportConnection> AcceptAsync(CancellationToken cancellationToken = default)
            => new Connection(await inner.AcceptAsync(cancellationToken), counter);
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    internal sealed class Dialer(IClientTransportFactory inner, Counter counter) : IClientTransportFactory
    {
        public async ValueTask<ITransportConnection> ConnectAsync(CancellationToken cancellationToken = default)
            => new Connection(await inner.ConnectAsync(cancellationToken), counter);
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}

internal static class Program
{
    private const int Warmup = 16, Samples = 128;

    private static async Task Main(string[] args)
    {
        if (args.Length != 1) throw new ArgumentException("Specify the JSON output path.");
        var startedMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        using var guard = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        var rows = new List<object>();
        foreach (bool pipe in new[] { false, true })
            await RunAsync(pipe, rows, guard.Token);
        var result = new
        {
            commit = Environment.GetEnvironmentVariable("GITHUB_SHA"),
            serverCommit = Revision(typeof(SharpLinkNode).Assembly),
            providerCommit = Revision(typeof(SharpLinkZstdCompressionProvider).Assembly),
            serverSha256 = Digest(typeof(SharpLinkNode).Assembly),
            providerSha256 = Digest(typeof(SharpLinkZstdCompressionProvider).Assembly),
            run = Environment.GetEnvironmentVariable("GITHUB_RUN_ID"),
            attempt = Environment.GetEnvironmentVariable("GITHUB_RUN_ATTEMPT"),
            startedMs,
            completedMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            runtime = Environment.Version.ToString(),
            cores = Environment.ProcessorCount,
            serverGc = System.Runtime.GCSettings.IsServerGC,
            profile = SharpLinkZstdCompressionProvider.Profile,
            warmupPerRow = Warmup,
            samplesPerRow = Samples,
            rows
        };
        await File.WriteAllTextAsync(args[0], JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }), guard.Token);
    }

    private static string? Revision(Assembly assembly) =>
        assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+').Last();

    private static string Digest(Assembly assembly) =>
        Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(assembly.Location)));

    private static async Task RunAsync(bool pipe, List<object> rows, CancellationToken ct)
    {
        var name = "sl-compress-" + Guid.NewGuid().ToString("N");
        var up = new Counter();
        var down = new Counter();
        using var runtime = new SharpLinkRuntimeContextBuilder()
            .Configure(o => o.Compression.Providers.Add(new SharpLinkZstdCompressionProvider())).Build();
        var accepted = new TaskCompletionSource<PeerSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = SharpLinkNode.CreateBuilder()
            .Listen("in", _ => ValueTask.FromResult<IServerTransportListener>(new Counter.Listener(
                pipe ? new NamedPipeServerTransportListener(name) : new SocketServerTransportListener(new IPEndPoint(IPAddress.Loopback, 0)), down)))
            .UseRuntimeContext(runtime).AllowAnonymous("in")
            .OnPeerConnected(peer => { accepted.TrySetResult(peer); return default; }).Build();
        await using var first = await server.CreateServiceAsync<IMeasure>(new Measure(), Expose.On("in"), ct);
        await server.StartAsync(ct);
        await using var client = SharpLinkNode.CreateBuilder()
            .Dial("out", () => new Counter.Dialer(pipe ? new NamedPipeClientTransportFactory(name) :
                new SocketClientTransportFactory(server.GetLocalEndPoint("in")!), up))
            .UseRuntimeContext(runtime).AllowAnonymous("out").Build();
        await using var second = await client.CreateServiceAsync<IMeasure>(new Measure(), Expose.On("out"), ct);
        await client.StartAsync(ct);
        var forward = await client.OpenSessionAsync("out", ct);
        var reverse = await accepted.Task.WaitAsync(ct);
        if (forward.CompressionProfile != SharpLinkZstdCompressionProvider.Profile ||
            reverse.CompressionProfile != forward.CompressionProfile) throw new InvalidDataException("Wrong profile.");

        var repeated = Enumerable.Repeat((byte)43, 8192).ToArray();
        var random = new byte[repeated.Length];
        new Random(2026).NextBytes(random);
        var small = new byte[512];
        using var process = Process.GetCurrentProcess();
        for (int round = 0; round < 5; round++)
            for (int position = 0; position < 6; position++)
                for (int direction = 0; direction < 2; direction++)
                {
                    var mode = (position + round) % 6;
                    bool callback = (round + direction) % 2 != 0;
                    var (session, sender, receiver, request, response) = callback
                        ? (reverse, server, client, down, up) : (forward, client, server, up, down);
                    var payload = mode switch { 4 => random, 5 => small, _ => repeated };
                    var proxy = session.GetProxy<IMeasure>();
                    await sender.UpdateCompressionAsync(new() { Enabled = mode != 0 && mode != 2 }, cancellationToken: ct);
                    await session.SetResponseCompressionAsync(mode != 0 && mode != 1, ct);
                    for (int i = 0; i < Warmup; i++) await CheckAsync();
                    var tx = sender.CompressionSnapshot;
                    var rx = receiver.CompressionSnapshot;
                    var samples = new double[Samples];
                    long requestStart = Interlocked.Read(ref request.Bytes), responseStart = Interlocked.Read(ref response.Bytes);
                    var cpu = process.TotalProcessorTime;
                    var allocated = GC.GetTotalAllocatedBytes(true);
                    for (int i = 0; i < Samples; i++)
                    {
                        var start = Stopwatch.GetTimestamp();
                        await CheckAsync();
                        samples[i] = Stopwatch.GetElapsedTime(start).TotalMicroseconds;
                    }
                    var allocation = GC.GetTotalAllocatedBytes(true) - allocated;
                    var cpuMilliseconds = (process.TotalProcessorTime - cpu).TotalMilliseconds;
                    var requestBytes = Interlocked.Read(ref request.Bytes) - requestStart;
                    var responseBytes = Interlocked.Read(ref response.Bytes) - responseStart;
                    var encodedRequests = sender.CompressionSnapshot.CompressedRequests - tx.CompressedRequests;
                    var encodedResponses = receiver.CompressionSnapshot.CompressedResponses - rx.CompressedResponses;
                    if (encodedRequests != (mode is 1 or 3 ? Samples : 0) ||
                        encodedResponses != (mode is 2 or 3 ? Samples : 0) ||
                        (requestBytes < payload.Length * Samples) != (encodedRequests > 0) ||
                        (responseBytes < payload.Length * Samples) != (encodedResponses > 0) ||
                        requestBytes <= 0 || responseBytes <= 0)
                        throw new InvalidDataException("Compression decision disagrees with the transport byte count.");
                    foreach (var node in new[] { sender, receiver })
                        if (node.CompressionSnapshot is not { ActiveDecoders: 0, CompressedBytes: 0, ExpandedBytes: 0 })
                            throw new InvalidDataException("Outstanding decoder reservations.");
                    Array.Sort(samples);
                    rows.Add(new
                    {
                        transport = pipe ? "named-pipe" : "tcp", round = round + 1, position = position + 1,
                        callback, mode = new[] { "raw", "requests", "responses", "both", "random", "small" }[mode],
                        payloadBytes = payload.Length, validated = Samples, requestBytes, responseBytes,
                        encodedRequests, encodedResponses, cpuMilliseconds, allocatedBytes = allocation,
                        p50Us = samples[(Samples - 1) / 2], p99Us = samples[(int)Math.Ceiling(Samples * .99) - 1],
                        maxUs = samples[^1], sortedUs = samples
                    });

                    async ValueTask CheckAsync()
                    {
                        var result = await proxy.Echo(payload, ct);
                        if (!payload.AsSpan().SequenceEqual(result)) throw new InvalidDataException("Echo mismatch.");
                    }
                }
    }
}
