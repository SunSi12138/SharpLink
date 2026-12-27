using System.Diagnostics;
using System.Text.Json;
using SharpLink.Runtime;
using SharpLink.Sdk;

namespace SharpLink.Transport.Quic.Tests;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if ((args is ["smoke"] || args is [_, "quic", ..]) &&
            (!QuicConnection.IsSupported || !QuicListener.IsSupported))
        {
            Console.Error.WriteLine("UNSUPPORTED QUIC requires MsQuic and TLS 1.3.");
            return 77;
        }

        if (args is ["smoke"])
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            await Smoke.RunAsync(timeout.Token).WaitAsync(timeout.Token);
            Console.WriteLine("QUIC_SMOKE_PASS");
            return 0;
        }
        if (args.Length < 5 || args[1] is not ("quic" or "tcp"))
            throw new ArgumentException("Expected smoke, server or client with quic|tcp (see README).");

        var endpoint = new IPEndPoint(IPAddress.Parse(args[2]), int.Parse(args[3]));
        if (args[0] == "server" && args.Length == 5)
        {
            using var credential = ProbeCredential.ReadForEndpoint(endpoint);
            using var certificates = new TestCertificates();
            await using var server = await StartAsync(args[1], endpoint, certificates.Server, credential,
                CancellationToken.None);
            using (var file = new FileStream(args[4], FileMode.CreateNew, FileAccess.Write, FileShare.None))
                file.Write(certificates.Root.RawData);
            Console.WriteLine($"READY {((IPEndPoint)server.Endpoint).Port}");
            var terminal = server.Runtime.WaitForShutdownAsync();
            await Task.WhenAny(terminal, Task.Run(Console.ReadLine));
            if (server.Ledger is { } ledger)
            {
                var report = await ledger.StopAsync(server.Runtime, CancellationToken.None);
                Console.WriteLine(JsonSerializer.Serialize(report, JsonSerializerOptions.Web));
                return report.Drained ? 0 : 1;
            }
            await server.Runtime.StopAsync(TimeSpan.FromSeconds(10));
            await terminal;
            return 0;
        }
        if (args[0] == "client" && args.Length is 9 or 10)
        {
            using var credential = ProbeCredential.ReadForEndpoint(endpoint);
            using var root = X509CertificateLoader.LoadCertificateFromFile(args[4]);
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(30));
            return await RunClientAsync(args[1], endpoint, root, int.Parse(args[5]), int.Parse(args[6]),
                int.Parse(args[7]), args[8], args.Length == 10 ? int.Parse(args[9]) : 12, credential, timeout.Token);
        }
        throw new ArgumentException("Unexpected arguments (see README).");
    }

    internal sealed record ServerHandle(ISharpLinkServer Runtime, EndPoint Endpoint, ProbeLedger? Ledger) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Runtime.DisposeAsync();
    }

    internal static async Task<ServerHandle> StartAsync(string transport, IPEndPoint endpoint,
        X509Certificate2 certificate, ProbeCredential? credential, CancellationToken token)
    {
        var builder = SharpLinkServerBuilder.Create();
        var ledger = credential is null ? null : new ProbeLedger();
        builder.ReplaceService<IProbeService>(new ProbeService { Ledger = ledger });
        if (credential is not null)
            builder.UseAuthenticator(credential.Server()).RequireAuthentication();
        else if (!IPAddress.IsLoopback(endpoint.Address))
            throw new InvalidOperationException("Missing non-loopback server authentication.");
        if (transport == "quic")
            builder.UseTransport(await QuicServerTransportListener.ListenAsync(endpoint, certificate, token));
        else
            builder.UseTcp(endpoint.Port, new SslServerAuthenticationOptions
            {
                EnabledSslProtocols = SslProtocols.Tls13,
                ServerCertificate = certificate
            }, endpoint.Address);
        var local = builder.Transport!.LocalEndPoint!;
        var server = builder.Build();
        try
        {
            await server.StartAsync(token);
            return new ServerHandle(server, local, ledger);
        }
        catch
        {
            await server.DisposeAsync();
            throw;
        }
    }

    private sealed class ObservedFactory(IClientTransportFactory inner) : IClientTransportFactory
    {
        internal readonly System.Collections.Concurrent.ConcurrentQueue<string> SessionIds = new();

        public async ValueTask<ITransportConnection> ConnectAsync(CancellationToken cancellationToken = default)
        {
            var session = await inner.ConnectAsync(cancellationToken);
            SessionIds.Enqueue(session.Id);
            return session;
        }

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    internal static async Task<int> RunClientAsync(string transport, IPEndPoint endpoint, X509Certificate2 root,
        int sessions, int concurrency, int count, string workload, int warmup,
        ProbeCredential? credential, CancellationToken token)
    {
        if (sessions is < 1 or > 64 || concurrency < sessions || concurrency > 1024 || count < sessions || count > 1_000_000 ||
            warmup is < 0 or > 1_000_000 || workload is not ("unary" or "named" or "duplex" or "mixed"))
            throw new ArgumentException("Invalid workload or bounds (see README).");

        var builder = SharpClientBuilder.Create();
        if (credential is not null)
            builder.UseAuthenticator(credential.Client());
        else if (!IPAddress.IsLoopback(endpoint.Address))
            throw new InvalidOperationException("Missing non-loopback client authentication.");
        var quic = transport == "quic" ? new QuicClientTransportFactory(endpoint, "localhost", root) : null;
        var factory = new ObservedFactory(quic is null
            ? new SocketClientTransportFactory(endpoint, tlsOptions: TestCertificates.ClientTls(root))
            : quic);
        await using var client = builder.UseTransport(factory)
            .UseRequestTimeout(TimeSpan.FromSeconds(15))
            .UseConnectionPool(pool => pool.MinConnections = pool.MaxConnections = sessions).Build();
        var proxy = client.CreateProxy<IProbeService>(new RpcProxyOptions { BalancePreparedEndpoints = true });
        var timer = Stopwatch.StartNew();
        await client.ConnectAsync(token);
        var ready = await client.WaitForReadinessAsync(1, token);
        var connectUs = timer.Elapsed.TotalMicroseconds;
        if (ready.ReadyConnections != sessions)
            throw new InvalidDataException("Incomplete fixed session pool.");
        timer.Restart();
        await proxy.PrepareAsync(TimeSpan.FromSeconds(15), token);
        var prepareUs = timer.Elapsed.TotalMicroseconds;
        timer.Restart();
        var authenticated = credential is not null;
        await Payload.InvokeAsync(proxy.Service, "unary", -1, authenticated, token);
        var firstCallUs = timer.Elapsed.TotalMicroseconds;

        string[] kinds = workload == "mixed" ? ["unary", "named", "duplex"] : [workload];
        for (var i = 0; i < warmup; i++)
            await Payload.InvokeAsync(proxy.Service, kinds[i % kinds.Length], -2 - i, authenticated, token);

        var operations = Enumerable.Range(0, count).Select(i => kinds[i % kinds.Length]).ToArray();
        var latencyUs = new double?[count];
        var serverSessionIds = new string?[count];
        var errors = 0;
        var next = -1;
        async Task WorkerAsync()
        {
            while (true)
            {
                var id = Interlocked.Increment(ref next);
                if (id >= count)
                    return;
                token.ThrowIfCancellationRequested();
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(TimeSpan.FromSeconds(15));
                var start = Stopwatch.GetTimestamp();
                try
                {
                    serverSessionIds[id] = await Payload.InvokeAsync(proxy.Service, operations[id], id,
                        authenticated, deadline.Token);
                    latencyUs[id] = Stopwatch.GetElapsedTime(start).TotalMicroseconds;
                }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    if (Interlocked.Increment(ref errors) <= 3)
                        Console.Error.WriteLine($"Operation {id} ({operations[id]}) failed: {ex}");
                }
            }
        }

        timer.Restart();
        await Task.WhenAll(Enumerable.Range(0, concurrency).Select(_ => WorkerAsync()));
        var elapsedSeconds = timer.Elapsed.TotalSeconds;
        var finalReady = client.GetReadinessSnapshot().ReadyConnections;
        await client.StopAsync(token);
        var sample = latencyUs.OfType<double>().Order().ToArray();
        double? Percentile(double p) => sample.Length == 0 ? null : sample[(int)Math.Ceiling(p * sample.Length) - 1];
        var sessionIds = factory.SessionIds.ToArray();
        var callsPerServerSession = serverSessionIds.OfType<string>().CountBy(id => id).ToDictionary();
        var physicalConnections = quic?.ConnectionsOpened ?? sessionIds.Length;
        var topologyValid = finalReady == sessions && sessionIds.Length == sessions &&
            sessionIds.Distinct().Count() == sessions && physicalConnections == (quic is null ? sessions : 1) &&
            callsPerServerSession.Count == sessions && callsPerServerSession.Values.Sum() == sample.Length &&
            (quic is null || MatchingStreams(sessionIds, callsPerServerSession.Keys));
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            transport, runtime = Environment.Version.ToString(), pid = Environment.ProcessId, sessions, authenticated,
            physicalConnections, sessionIds, callsPerServerSession, topologyValid, concurrency, workload, warmup, count, errors,
            connectUs, prepareUs, firstCallUs, elapsedSeconds, throughput = sample.Length / elapsedSeconds,
            p50Us = Percentile(0.5), p95Us = Percentile(0.95), p99Us = Percentile(0.99), latencyUs, operations,
            serverSessionIds
        }));
        return errors == 0 && topologyValid && sample.Length == count ? 0 : 1;
    }

    // Parent GUIDs are local to each process; QUIC stream IDs agree across the wire.
    private static bool MatchingStreams(IEnumerable<string> client, IEnumerable<string> server)
    {
        static HashSet<long> Streams(IEnumerable<string> ids)
        {
            string? parent = null;
            var streams = new HashSet<long>();
            foreach (var id in ids)
            {
                var parts = id.Split('/');
                if (parts.Length != 2 || !Guid.TryParseExact(parts[0], "N", out _) ||
                    !long.TryParse(parts[1], out var stream) || !streams.Add(stream))
                    throw new InvalidDataException("Invalid QUIC session identifier.");
                parent ??= parts[0];
                if (parent != parts[0])
                    throw new InvalidDataException("Multiple QUIC connections observed.");
            }
            return streams;
        }
        return Streams(client).SetEquals(Streams(server));
    }
}
