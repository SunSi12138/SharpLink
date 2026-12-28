using System.Diagnostics;
using System.Text.Json;
using SharpLink.Runtime;
using SharpLink.Sdk;

namespace SharpLink.Transport.Quic.Tests;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if ((args is ["smoke"] || args is [_, "quic" or "quic-split", ..]) &&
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
        if (args.Length < 5 || args[1] is not ("quic" or "quic-split" or "tcp"))
            throw new ArgumentException("Expected smoke, server or client with quic|quic-split|tcp (see README).");

        var endpoint = new IPEndPoint(IPAddress.Parse(args[2]), int.Parse(args[3]));
        if (args[0] == "server" && args.Length is 5 or 6)
        {
            int? measuredCount = args.Length == 6 ? int.Parse(args[5]) : null;
            if (measuredCount is < 1 or > 1_000_000)
                throw new ArgumentException("Invalid measured RPC count.");
            using var credential = ProbeCredential.ReadForEndpoint(endpoint);
            using var certificates = new TestCertificates();
            await using var server = await StartAsync(args[1], endpoint, certificates.Server, credential,
                CancellationToken.None, measuredCount);
            using (var file = new FileStream(args[4], FileMode.CreateNew, FileAccess.Write, FileShare.None))
                file.Write(certificates.Root.RawData);
            Console.WriteLine($"READY {((IPEndPoint)server.Endpoint).Port}");
            var terminal = server.Runtime.WaitForShutdownAsync();
            await Task.WhenAny(terminal, Task.Run(Console.ReadLine));
            if (server.Ledger is { } ledger)
            {
                var report = await ledger.StopAsync(server.Runtime, CancellationToken.None);
                Console.WriteLine(JsonSerializer.Serialize(report, JsonSerializerOptions.Web));
                var countValid = measuredCount is null || report.Calls.Count(call => call.Id >= 0) == measuredCount;
                return report.Drained && countValid ? 0 : 1;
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
        X509Certificate2 certificate, ProbeCredential? credential, CancellationToken token, int? measuredCount = null)
    {
        var builder = SharpLinkServerBuilder.Create();
        var ledger = credential is null && measuredCount is null ? null : new ProbeLedger(measuredCount);
        builder.ReplaceService<IProbeService>(new ProbeService { Ledger = ledger });
        if (credential is not null)
            builder.UseAuthenticator(credential.Server()).RequireAuthentication();
        else if (!IPAddress.IsLoopback(endpoint.Address))
            throw new InvalidOperationException("Missing non-loopback server authentication.");
        if (transport is "quic" or "quic-split")
            builder.UseTransport(await QuicServerTransportListener.ListenAsync(
                endpoint, certificate, token, ProbeWindow.Selected?.Create()));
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

    private sealed class ObservedFactory(int sessions) : IClientTransportFactory
    {
        private int _attempts;
        private int _disposed;
        internal readonly List<IClientTransportFactory> Factories = [];
        internal readonly System.Collections.Concurrent.ConcurrentQueue<(string Id, string? Suite)> Connected = new();

        internal bool NoRedials => _attempts == sessions;
        internal int PhysicalConnections => Factories[0] is QuicClientTransportFactory
            ? Factories.Cast<QuicClientTransportFactory>().Sum(factory => factory.ConnectionsOpened)
            : Connected.Count;

        public async ValueTask<ITransportConnection> ConnectAsync(CancellationToken cancellationToken = default)
        {
            var attempt = Interlocked.Increment(ref _attempts);
            if (attempt > sessions)
                throw new InvalidOperationException("Unexpected redial in a fixed probe pool.");
            var factory = Factories.Count == 1 ? Factories[0] : Factories[attempt - 1];
            var session = await factory.ConnectAsync(cancellationToken);
            try
            {
                var suite = session is QuicSessionConnection q ? q.NegotiatedCipherSuite.ToString() : null;
                Connected.Enqueue((session.Id, suite));
                return session;
            }
            catch
            {
                await session.DisposeAsync();
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            // The client owns the wrapper after Build. The caller also covers partial setup.
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                await Task.WhenAll(Factories.Select(async factory => await factory.DisposeAsync()));
        }
    }

    internal static async Task<int> RunClientAsync(string transport, IPEndPoint endpoint, X509Certificate2 root,
        int sessions, int concurrency, int count, string workload, int warmup,
        ProbeCredential? credential, CancellationToken token)
    {
        if (sessions is < 1 or > 64 || concurrency < sessions || concurrency > 1024 || count < sessions || count > 1_000_000 ||
            warmup is < 0 or > 1_000_000 || workload is not ("unary" or "named" or "duplex" or "mixed"))
            throw new ArgumentException("Invalid workload or bounds (see README).");
        // QuicServerTransportListener dedicates one of its 16 workers to each physical connection.
        if (transport == "quic-split" && sessions > 16)
            throw new ArgumentException("quic-split supports at most 16 sessions.");

        using var trace = new ProbeTlsLog();
        var builder = SharpClientBuilder.Create();
        if (transport == "tcp")
            builder.UseLoggerFactory(trace);
        if (credential is not null)
            builder.UseAuthenticator(credential.Client());
        else if (!IPAddress.IsLoopback(endpoint.Address))
            throw new InvalidOperationException("Missing non-loopback client authentication.");
        await using var factory = new ObservedFactory(sessions);
        var factoryCount = transport == "quic-split" ? sessions : 1;
        for (var i = 0; i < factoryCount; i++)
            factory.Factories.Add(transport == "tcp"
                ? new SocketClientTransportFactory(endpoint, tlsOptions: TestCertificates.ClientTls(root))
                : new QuicClientTransportFactory(endpoint, "localhost", root, ProbeWindow.Selected?.Create()));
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
        var firstSession = await Payload.InvokeAsync(proxy.Service, "unary", -1, authenticated, token);
        var firstCallUs = timer.Elapsed.TotalMicroseconds;

        string[] kinds = workload == "mixed" ? ["unary", "named", "duplex"] : [workload];
        var setupSessions = new HashSet<string> { firstSession };
        for (var i = 0; i < warmup; i++)
            setupSessions.Add(await Payload.InvokeAsync(proxy.Service, kinds[i % kinds.Length], -2 - i, authenticated, token));

        var operations = Enumerable.Range(0, count).Select(i => kinds[i % kinds.Length]).ToArray();
        var latencyUs = new double?[count];
        var serverSessionIds = new string?[count];
        // Both network namespaces use the same host monotonic clock. Keep failed calls
        // on the timeline too, without treating an elapsed timeout as a latency sample.
        var started = new long[count];
        var finished = new long[count];
        var failures = new string?[count];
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
                var start = started[id] = Stopwatch.GetTimestamp();
                try
                {
                    serverSessionIds[id] = await Payload.InvokeAsync(proxy.Service, operations[id], id,
                        authenticated, deadline.Token);
                    var end = finished[id] = Stopwatch.GetTimestamp();
                    latencyUs[id] = Stopwatch.GetElapsedTime(start, end).TotalMicroseconds;
                }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    finished[id] = Stopwatch.GetTimestamp();
                    failures[id] = ex is OperationCanceledException && deadline.IsCancellationRequested
                        ? "callerDeadline" : ex.GetType().Name;
                    if (Interlocked.Increment(ref errors) <= 3)
                        Console.Error.WriteLine($"Operation {id} ({operations[id]}) failed: {ex}");
                }
            }
        }

        var cpuStart = ProbeCpu.Start();
        await Task.WhenAll(Enumerable.Range(0, concurrency).Select(_ => WorkerAsync()));
        var cpu = cpuStart.Finish();
        var elapsedSeconds = cpu.ElapsedMs / 1000;
        var finalReady = client.GetReadinessSnapshot().ReadyConnections;
        await client.StopAsync(token);
        var sample = latencyUs.OfType<double>().Order().ToArray();
        double? Percentile(double p) => sample.Length == 0 ? null : sample[(int)Math.Ceiling(p * sample.Length) - 1];
        var connected = factory.Connected.ToArray();
        var sessionIds = connected.Select(item => item.Id).ToArray();
        var cipherSuites = transport == "tcp"
            ? trace.Suites.ToArray()
            : connected.Select(item => item.Suite ?? throw new InvalidDataException("Missing QUIC cipher suite.")).ToArray();
        var callsPerServerSession = serverSessionIds.OfType<string>().CountBy(id => id).ToDictionary();
        var physicalConnections = factory.PhysicalConnections;
        var topologyValid = factory.NoRedials && finalReady == sessions && sessionIds.Length == sessions &&
            sessionIds.Distinct().Count() == sessions && physicalConnections == (transport == "quic" ? 1 : sessions) &&
            callsPerServerSession.Count == sessions && callsPerServerSession.Values.Sum() == sample.Length &&
            setupSessions.IsSubsetOf(callsPerServerSession.Keys) &&
            (transport switch
            {
                "tcp" => true,
                "quic" => MatchingStreams(sessionIds, callsPerServerSession.Keys),
                "quic-split" => SeparateConnections(sessionIds) && SeparateConnections(callsPerServerSession.Keys),
                _ => false
            });
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            transport, runtime = Environment.Version.ToString(), pid = Environment.ProcessId, sessions, authenticated,
            physicalConnections, sessionIds, callsPerServerSession, topologyValid, concurrency, workload, warmup, count, errors,
            connectUs, prepareUs, firstCallUs, elapsedSeconds, throughput = sample.Length / elapsedSeconds,
            p50Us = Percentile(0.5), p95Us = Percentile(0.95), p99Us = Percentile(0.99), latencyUs, operations,
            serverSessionIds, cipherSuites, cpu, window = ProbeWindow.Selected,
            clockHz = Stopwatch.Frequency, started, finished, failures
        }, JsonSerializerOptions.Web));
        return errors == 0 && topologyValid && sample.Length == count && cipherSuites.Length == sessions ? 0 : 1;
    }

    private static bool SeparateConnections(IEnumerable<string> ids)
    {
        var parents = new HashSet<Guid>();
        foreach (var id in ids)
        {
            if (id.Length != 34 || !id.EndsWith("/0", StringComparison.Ordinal) ||
                !Guid.TryParseExact(id.AsSpan(0, 32), "N", out var parent) || !parents.Add(parent))
                return false;
        }
        return true;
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
