using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text.Json;
using SharpLink.Sdk;

namespace SharpLink.Transport.Quic.Tests;

[RpcContract]
public interface ITransportMeasure : IService
{
    ValueTask<byte[]> Echo(byte[] payload, CancellationToken cancellationToken);
}

// Each endpoint is a distinct process. Only the public CA travels over stdio.
internal static class TransportMeasure
{
    private const int Sessions = 4;
    private const int Workers = 8;
    private const int Warmup = 32;
    private const int Operations = 512;
    private const int Size = 256;

    private sealed class EchoService : ITransportMeasure
    {
        internal readonly int[] Seen = new int[Sessions + Warmup + Operations];

        public ValueTask<byte[]> Echo(byte[] payload, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var id = BinaryPrimitives.ReadInt32LittleEndian(payload);
            if (payload.Length != Size || Interlocked.Increment(ref Seen[id]) != 1)
                throw new InvalidDataException("Duplicate or malformed request.");
            return ValueTask.FromResult(payload);
        }
    }

    private sealed class Window : IDisposable
    {
        private readonly ConcurrentQueue<double> _send = new();
        private readonly ConcurrentQueue<double> _admission = new();
        private readonly MeterListener _listener = new();
        private readonly Process _process = Process.GetCurrentProcess();
        private readonly TimeSpan _cpu;

        internal Window()
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter == SharpLinkTelemetry.Meter && instrument.Name == "rpc.queue.duration")
                    listener.EnableMeasurementEvents(instrument);
            };
            _listener.SetMeasurementEventCallback<double>((_, seconds, labels, _) =>
            {
                foreach (var label in labels)
                {
                    if (label.Key != "rpc.stage") continue;
                    if (label.Value is "send") _send.Enqueue(seconds * 1e6);
                    if (label.Value is "admission") _admission.Enqueue(seconds * 1e6);
                }
            });
            _listener.Start();
            _cpu = _process.TotalProcessorTime;
        }

        internal object Finish()
        {
            _process.Refresh();
            return new
            {
                cpuMs = (_process.TotalProcessorTime - _cpu).TotalMilliseconds,
                rss = _process.WorkingSet64,
                sendQueueUs = _send.ToArray(),
                admissionQueueUs = _admission.ToArray()
            };
        }

        public void Dispose()
        {
            _listener.Dispose();
            _process.Dispose();
        }
    }

    private static async Task WaitAsync(string expected, CancellationToken token)
    {
        if (await Console.In.ReadLineAsync(token) != expected)
            throw new InvalidDataException("The transport driver left its expected phase.");
    }

    private static void Report<T>(T value) => Console.WriteLine(JsonSerializer.Serialize(value));

    internal static async Task<int> RunAsync(string[] args)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var token = timeout.Token;
        if (args is not ["--measure", "listen" or "dial", "tls" or "shared" or "exclusive"])
            throw new ArgumentException("Usage: --measure listen|dial tls|shared|exclusive");
        if (args[1] == "listen") await ListenAsync(args[2], token);
        else await DialAsync(args[2], token);
        return 0;
    }

    private static async Task ListenAsync(string transport, CancellationToken token)
    {
        using var certs = new TestCertificates();
        var builder = SharpLinkNode.CreateBuilder();
        QuicServerTransportListener? listener = null;
        if (transport == "tls")
            builder.ListenTcp("in", IPAddress.Loopback, 0, new()
            {
                ServerCertificate = certs.Server,
                EnabledSslProtocols = SslProtocols.Tls13
            });
        else builder.Listen("in", async ct =>
            listener = await QuicServerTransportListener.ListenAsync(new(IPAddress.Loopback, 0), certs.Server, ct));
        await using var server = builder.AllowAnonymous("in").Build();
        var instance = new EchoService();
        await using var service = await server.CreateServiceAsync<ITransportMeasure>(instance, Expose.On("in"), token);
        await server.StartAsync(token);
        var endpoint = (IPEndPoint)server.GetLocalEndPoint("in")!;
        Report(new { port = endpoint.Port, root = Convert.ToBase64String(certs.Root.RawData) });
        await WaitAsync("start", token);
        using var window = new Window();
        Report(new { ready = server.Peers.Sessions.Count, parents = listener?.ConnectionsAccepted ?? server.Peers.Sessions.Count });
        await WaitAsync("finish", token);
        var metrics = window.Finish();
        if (instance.Seen.Any(count => count != 1)) throw new InvalidDataException("Missing or duplicate execution.");
        Report(new
        {
            metrics,
            executed = instance.Seen.Length,
            sessions = server.Peers.Sessions.Count,
            parents = listener?.ConnectionsAccepted ?? server.Peers.Sessions.Count
        });
        await WaitAsync("quit", token);
    }

    private static async Task DialAsync(string transport, CancellationToken token)
    {
        using var info = JsonDocument.Parse(await Console.In.ReadLineAsync(token) ?? throw new EndOfStreamException());
        using var root = X509CertificateLoader.LoadCertificate(info.RootElement.GetProperty("root").GetBytesFromBase64());
        var socket = new IPEndPoint(IPAddress.Loopback, info.RootElement.GetProperty("port").GetInt32());
        var builder = SharpLinkNode.CreateBuilder();
        QuicClientTransportFactory? factory = null;
        if (transport == "tls") builder.DialTcp("out", "127.0.0.1", socket.Port, TestCertificates.ClientTls(root));
        else
        {
            var options = new QuicTransportOptions
            {
                DialConnections = transport == "shared" ? 1 : Sessions,
                SessionsPerConnection = transport == "shared" ? Sessions : 1,
                PrivateRoot = root
            };
            builder.Dial("out", () => factory = new QuicClientTransportFactory(socket, "localhost", options));
        }
        await using var client = builder.AllowAnonymous("out").Build();
        await client.StartAsync(token);
        var proxies = new ITransportMeasure[Sessions];
        var handshakes = new double[Sessions];
        var first = new double[Sessions];
        var payloads = Enumerable.Range(0, Sessions + Warmup + Operations).Select(id =>
        {
            var bytes = new byte[Size];
            new Random(id).NextBytes(bytes);
            BinaryPrimitives.WriteInt32LittleEndian(bytes, id);
            return bytes;
        }).ToArray();
        async Task<double> EchoAsync(int id)
        {
            var start = Stopwatch.GetTimestamp();
            var result = await proxies[id % Sessions].Echo(payloads[id], token);
            var latency = Stopwatch.GetElapsedTime(start).TotalMicroseconds;
            if (!result.AsSpan().SequenceEqual(payloads[id])) throw new InvalidDataException("Wrong response.");
            return latency;
        }

        for (int i = 0; i < Sessions; i++)
        {
            var start = Stopwatch.GetTimestamp();
            var session = await client.OpenSessionAsync("out", token);
            handshakes[i] = Stopwatch.GetElapsedTime(start).TotalMicroseconds;
            proxies[i] = session.GetProxy<ITransportMeasure>();
            first[i] = await EchoAsync(i);
        }
        for (int i = 0; i < Warmup; i++) await EchoAsync(Sessions + i);
        Report(new { ready = client.Peers.Sessions.Count, parents = factory?.ConnectionsOpened ?? client.Peers.Sessions.Count });
        await WaitAsync("start", token);
        using var window = new Window();
        var samples = new double[Operations];
        int failures = 0;
        var started = Stopwatch.GetTimestamp();
        await Task.WhenAll(Enumerable.Range(0, Workers).Select(async worker =>
        {
            for (int i = worker; i < Operations; i += Workers)
            {
                try { samples[i] = await EchoAsync(Sessions + Warmup + i); }
                catch (Exception) when (!token.IsCancellationRequested) { Interlocked.Increment(ref failures); }
            }
        }));
        var duration = Stopwatch.GetElapsedTime(started);
        Report(new
        {
            metrics = window.Finish(),
            handshakeUs = handshakes,
            firstUs = first,
            latencyUs = samples,
            elapsedSeconds = duration.TotalSeconds,
            failures,
            workers = Workers,
            bytes = Size,
            sessions = client.Peers.Sessions.Count,
            parents = factory?.ConnectionsOpened ?? client.Peers.Sessions.Count
        });
        await WaitAsync("quit", token);
    }
}
