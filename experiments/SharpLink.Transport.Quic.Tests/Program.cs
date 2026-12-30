using System.Diagnostics;
using System.Text.Json;
using SharpLink.Runtime;
using SharpLink.Sdk;

namespace SharpLink.Transport.Quic.Tests;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if ((args is ["smoke" or "lanes-smoke"] || args is [_, "quic" or "quic-split" or "quic-lanes", ..]) &&
            (!QuicConnection.IsSupported || !QuicListener.IsSupported))
        {
            Console.Error.WriteLine("UNSUPPORTED QUIC requires MsQuic and TLS 1.3.");
            return 77;
        }

        if (args is ["lanes-smoke"])
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            await Smoke.RunLanesAsync(timeout.Token).WaitAsync(timeout.Token);
            Console.WriteLine("QUIC_LANES_SMOKE_PASS");
            return 0;
        }
        if (args is ["smoke"])
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            await ProbeIoSmoke.RunAsync(timeout.Token).WaitAsync(timeout.Token);
            await Smoke.RunAsync(timeout.Token).WaitAsync(timeout.Token);
            Console.WriteLine("QUIC_SMOKE_PASS");
            return 0;
        }
        if (args.Length < 5 || args[1] is not ("quic" or "quic-split" or "quic-lanes" or "tcp"))
            throw new ArgumentException("Expected smoke, lanes-smoke, server or client with quic|quic-split|quic-lanes|tcp (see README).");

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
                var result = report with { Io = server.Io?.Snapshot() };
                Console.WriteLine(JsonSerializer.Serialize(result, JsonSerializerOptions.Web));
                var countValid = measuredCount is null || report.Calls.Count(call => call.Id >= 0) == measuredCount;
                return report.Drained && countValid ? 0 : 1;
            }
            await server.Runtime.StopAsync(TimeSpan.FromSeconds(10));
            await terminal;
            return 0;
        }
        if ((args[0] == "client" && args.Length is 9 or 10) ||
            (args[0] == "client-batching" && args.Length == 11))
        {
            using var credential = ProbeCredential.ReadForEndpoint(endpoint);
            using var root = X509CertificateLoader.LoadCertificateFromFile(args[4]);
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(30));
            return await RunClientAsync(args[1], endpoint, root, int.Parse(args[5]), int.Parse(args[6]),
                int.Parse(args[7]), args[8], args.Length >= 10 ? int.Parse(args[9]) : 12, credential, timeout.Token,
                ProbeMapping.Read(), Environment.GetEnvironmentVariable("SHARPLINK_QUIC_PARENTS"),
                Environment.GetEnvironmentVariable("SHARPLINK_QUIC_INITIAL"),
                args.Length == 11 ? ProbeBatching.Parse(args[10]) : null);
        }
        throw new ArgumentException("Unexpected arguments (see README).");
    }

    internal sealed record ServerHandle(ISharpLinkServer Runtime, EndPoint Endpoint, ProbeLedger? Ledger, ProbeIo? Io)
        : IAsyncDisposable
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
        var io = CreateIoObserver();
        if (transport == "quic-lanes")
        {
            if (io is not null)
                throw new ArgumentException("The single-stream IO observer cannot wrap QUIC lanes.");
            builder.UseTransport(await QuicServerTransportListener.ListenLanesAsync(
                endpoint, certificate, token, ProbeWindow.Selected?.Create()));
        }
        else if (transport is "quic" or "quic-split")
        {
            var listener = await QuicServerTransportListener.ListenAsync(
                endpoint, certificate, token, ProbeWindow.Selected?.Create());
            builder.UseTransport(io?.Wrap(listener) ?? listener);
        }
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
            return new ServerHandle(server, local, ledger, io);
        }
        catch
        {
            await server.DisposeAsync();
            throw;
        }
    }

    private static ProbeIo? CreateIoObserver()
        => Environment.GetEnvironmentVariable("SHARPLINK_QUIC_IO") == "1" ? new ProbeIo() : null;

    private sealed class ObservedFactory(int sessions, IClientTransportFactory factory, ProbeIo? io)
        : IClientTransportFactory
    {
        private int _attempts;
        private int _disposed;
        internal readonly System.Collections.Concurrent.ConcurrentQueue<(string Id, string? Suite)> Connected = new();

        internal readonly System.Collections.Concurrent.ConcurrentQueue<QuicLaneConnection> Lanes = new();

        internal int DialAttempts => Volatile.Read(ref _attempts);
        internal Action<int>? OnDial { get; set; }
        internal int? StreamsOpened => (factory as QuicClientTransportFactory)?.StreamsOpened;
        internal QuicClientTransportFactory.Opening?[]? Openings =>
            (factory as QuicClientTransportFactory)?.Openings;
        internal int PhysicalConnections => factory is QuicClientTransportFactory quic
            ? quic.ConnectionsOpened
            : Connected.Count;

        public async ValueTask<ITransportConnection> ConnectAsync(CancellationToken cancellationToken = default)
        {
            var attempt = Interlocked.Increment(ref _attempts);
            if (attempt > sessions)
                throw new InvalidOperationException("Unexpected redial in a fixed probe pool.");
            OnDial?.Invoke(attempt - 1);
            var session = await factory.ConnectAsync(cancellationToken);
            try
            {
                var suite = session switch
                {
                    QuicSessionConnection q => q.NegotiatedCipherSuite.ToString(),
                    QuicLaneConnection lanes => lanes.NegotiatedCipherSuite.ToString(),
                    _ => null
                };
                if (session is QuicLaneConnection bound)
                {
                    if (!Enum.GetValues<RpcFramePriority>().Select(bound.GetStreamId).SequenceEqual([0L, 4, 8, 12]))
                        throw new InvalidDataException("Unexpected QUIC priority mapping.");
                    Lanes.Enqueue(bound);
                }
                Connected.Enqueue((session.Id, suite));
                return io?.Wrap(session) ?? session;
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
                await factory.DisposeAsync();
        }
    }

    internal static async Task<int> RunClientAsync(string transport, IPEndPoint endpoint, X509Certificate2 root,
        int sessions, int concurrency, int count, string workload, int warmup,
        ProbeCredential? credential, CancellationToken token, ProbeMapping? mapping = null, string? parents = null,
        string? initial = null, SharpLinkPerformanceProfile? batching = null)
    {
        if (mapping?.UsesWorkers == true)
        {
            if (sessions != concurrency || workload != "mixed" || transport != "quic" || count % 3 != 0)
                throw new ArgumentException("The worker control needs one session per worker on one QUIC connection.");
        }
        else if (mapping is not null && (sessions != 3 || workload != "mixed" || transport == "tcp" || count % 3 != 0))
            throw new ArgumentException("The stream mapping control requires three QUIC sessions and mixed calls.");
        if (sessions is < 1 or > 64 || concurrency < sessions || concurrency > 1024 || count < sessions || count > 1_000_000 ||
            warmup is < 0 or > 1_000_000 || workload is not ("unary" or "named" or "duplex" or "mixed"))
            throw new ArgumentException("Invalid workload or bounds (see README).");
        // This probe uses one client pool and the default listener capacity, both limited to 16 connections.
        if ((transport is "quic-split" or "quic-lanes") && sessions > 16)
            throw new ArgumentException("Dedicated QUIC modes support at most 16 sessions.");

        using var trace = new ProbeTlsLog();
        if (credential is null && !IPAddress.IsLoopback(endpoint.Address))
            throw new InvalidOperationException("Missing non-loopback client authentication.");
        var io = CreateIoObserver();
        if (transport == "quic-lanes" && (io is not null || mapping is not null))
            throw new ArgumentException("Lane runs cannot use single-stream IO or mapping controls.");
        var expectedConnections = transport == "quic" ? 1 : sessions;
        int? initialConcurrency = initial switch
        {
            null => null,
            "1" => 1,
            "8" => 8,
            _ => throw new ArgumentException("Unknown initial connection concurrency.")
        };
        if (batching is not null && (transport, sessions, parents, initialConcurrency) != ("quic", 8, "8", 1))
            throw new ArgumentException("Batching requires eight QUIC sessions and parents with serial dials.");
        if (parents is not null || initialConcurrency is not null)
        {
            if (mapping is not null || io is not null || ProbeWindow.Selected is not null ||
                workload != "mixed" || count != 3000 || warmup != (batching is null ? 0 : 30) ||
                concurrency is not (16 or 64))
                throw new ArgumentException("Connection controls require a balanced mixed workload.");
            if (initialConcurrency is not null && (credential is null || concurrency != 64))
                throw new ArgumentException("Initial controls require authentication and concurrency 64.");
            expectedConnections = (transport, parents) switch
            {
                ("tcp", null) when initialConcurrency is not null && sessions == 8 => 8,
                ("quic", "1") when sessions == concurrency => 1,
                ("quic", "8") when sessions == 8 || sessions == concurrency => 8,
                ("quic", "3") when initialConcurrency is null && (sessions == 3 || sessions == concurrency) => 3,
                ("quic", "8") when initialConcurrency is null && (concurrency, sessions) is (16, 12) or (64, 16) => 8,
                _ => throw new ArgumentException("Unsupported transport, parent and session counts.")
            };
        }
        await using var factory = new ObservedFactory(sessions, transport == "tcp"
            ? new SocketClientTransportFactory(endpoint, tlsOptions: TestCertificates.ClientTls(root))
            : transport == "quic-lanes"
            ? QuicClientTransportFactory.CreateLanes(endpoint, "localhost", root, ProbeWindow.Selected?.Create(),
                dialSlots: expectedConnections)
            : new QuicClientTransportFactory(endpoint, "localhost", root, ProbeWindow.Selected?.Create(),
                physicalConnections: expectedConnections), io);
        await using var clients = new ProbeClients(mapping);
        clients.Build(factory, sessions, credential, transport == "tcp" ? trace : null, initialConcurrency, batching);
        // Readiness is published per session after the authenticated SharpLink handshake.
        // A transport open alone can complete synchronously on a shared QUIC connection.
        var readyBeforeDial = initialConcurrency is null ? null : new int[sessions];
        if (readyBeforeDial is not null)
            factory.OnDial = index => readyBeforeDial[index] = clients.ReadyCount;
        var authenticated = credential is not null;
        var connectStarted = Stopwatch.GetTimestamp();
        await clients.ConnectAsync(token);
        var connectedAt = Stopwatch.GetTimestamp();
        await clients.PrepareAsync(token);
        var preparedAt = Stopwatch.GetTimestamp();
        var firstSession = await Payload.InvokeAsync(clients.Select(0), "unary", -1, authenticated, token);
        var firstCallFinished = Stopwatch.GetTimestamp();
        var connectUs = Stopwatch.GetElapsedTime(connectStarted, connectedAt).TotalMicroseconds;
        var prepareUs = Stopwatch.GetElapsedTime(connectedAt, preparedAt).TotalMicroseconds;
        var firstCallUs = Stopwatch.GetElapsedTime(preparedAt, firstCallFinished).TotalMicroseconds;

        string[] kinds = workload == "mixed" ? ["unary", "named", "duplex"] : [workload];
        var setupSessions = new HashSet<string> { firstSession };
        for (var i = 0; i < warmup; i++)
            setupSessions.Add(await Payload.InvokeAsync(clients.Select(i), kinds[i % kinds.Length], -2 - i, authenticated, token));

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
        var workers = mapping?.UsesWorkers == true ? new int[count] : null;
        async Task WorkerAsync(int worker)
        {
            while (true)
            {
                var id = Interlocked.Increment(ref next);
                if (id >= count)
                    return;
                token.ThrowIfCancellationRequested();
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(TimeSpan.FromSeconds(15));
                if (workers is not null)
                    workers[id] = worker;
                var start = started[id] = Stopwatch.GetTimestamp();
                try
                {
                    serverSessionIds[id] = await Payload.InvokeAsync(
                        clients.Select(mapping?.Policy == "owned" ? worker : id), operations[id], id,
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
        await Task.WhenAll(Enumerable.Range(0, concurrency).Select(WorkerAsync));
        var measuredFinished = Stopwatch.GetTimestamp();
        var cpu = cpuStart.Finish(measuredFinished);
        var elapsedSeconds = cpu.ElapsedMs / 1000;
        var finalReady = clients.ReadyCount;
        var policy = batching is { } profile ? clients.CaptureBatching(profile) : null;
        await clients.StopAsync(token);
        var sample = latencyUs.OfType<double>().Order().ToArray();
        double? Percentile(double p) => sample.Length == 0 ? null : sample[(int)Math.Ceiling(p * sample.Length) - 1];
        var connected = factory.Connected.ToArray();
        var sessionIds = connected.Select(item => item.Id).ToArray();
        var cipherSuites = transport == "tcp"
            ? trace.Suites.ToArray()
            : connected.Select(item => item.Suite ?? throw new InvalidDataException("Missing QUIC cipher suite.")).ToArray();
        var callsPerServerSession = serverSessionIds.OfType<string>().CountBy(id => id).ToDictionary();
        var physicalConnections = factory.PhysicalConnections;
        var dialAttempts = factory.DialAttempts;
        var streamsOpened = factory.StreamsOpened;
        var laneBatches = transport != "quic-lanes" ? null : factory.Lanes
            .Select(lane => new { lane.Id, lane.Sent, lane.Received }).ToArray();
        var topologyValid = dialAttempts == sessions && finalReady == sessions && sessionIds.Length == sessions &&
            sessionIds.Distinct().Count() == sessions && physicalConnections == expectedConnections &&
            callsPerServerSession.Count == sessions && callsPerServerSession.Values.Sum() == sample.Length &&
            setupSessions.IsSubsetOf(callsPerServerSession.Keys) &&
            (mapping is null || mapping.Verify(transport, sessionIds, serverSessionIds, workers)) &&
            (laneBatches is null || (laneBatches.Length == sessions &&
                (workload != "mixed" || count < 3 || Enumerable.Range(0, 4).All(i =>
                    laneBatches.Any(lane => lane.Sent[i] > 0 || lane.Received[i] > 0))))) &&
            (transport == "tcp" || (streamsOpened == sessions * (transport == "quic-lanes" ? 4 : 1) &&
                ValidStreams(sessionIds, sessions, expectedConnections) &&
                ValidStreams(callsPerServerSession.Keys, sessions, expectedConnections)));
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            transport, runtime = Environment.Version.ToString(), pid = Environment.ProcessId, sessions, authenticated,
            physicalConnections, dialAttempts, streamsOpened, sessionIds, callsPerServerSession, topologyValid,
            concurrency, workload, warmup, count, errors, laneBatches,
            initial = initialConcurrency is null ? null : new ProbeInitial(initialConcurrency, readyBeforeDial,
                connectStarted, connectedAt, preparedAt, firstCallFinished, cpuStart.Timestamp, measuredFinished)
                { Batching = policy, Openings = policy is null ? factory.Openings : null },
            connectUs, prepareUs, firstCallUs, elapsedSeconds, throughput = sample.Length / elapsedSeconds,
            p50Us = Percentile(0.5), p95Us = Percentile(0.95), p99Us = Percentile(0.99), latencyUs, operations,
            serverSessionIds, cipherSuites, cpu, window = ProbeWindow.Selected,
            clockHz = Stopwatch.Frequency, started, finished, failures, mapping, workers, io = io?.Snapshot()
        }, JsonSerializerOptions.Web));
        return errors == 0 && topologyValid && sample.Length == count && cipherSuites.Length == sessions ? 0 : 1;
    }

    // Parent GUIDs are process-local. Check each side independently, including
    // stream numbering within every group even when several groups have equal size.
    private static bool ValidStreams(IEnumerable<string> ids, int sessions, int parents)
    {
        var groups = new Dictionary<Guid, HashSet<int>>();
        foreach (var id in ids)
        {
            if (id.Length < 34 || id[32] != '/' || !Guid.TryParseExact(id.AsSpan(0, 32), "N", out var parent) ||
                !int.TryParse(id.AsSpan(33), out var stream) || id != $"{parent:N}/{stream}")
                return false;
            if (!groups.TryGetValue(parent, out var streams))
            {
                streams = [];
                groups.Add(parent, streams);
            }
            if (!streams.Add(stream))
                return false;
        }
        var min = sessions / parents;
        var max = (sessions + parents - 1) / parents;
        return groups.Count == parents && groups.Values.All(streams =>
            streams.Count >= min && streams.Count <= max &&
            streams.SetEquals(Enumerable.Range(0, streams.Count).Select(i => 4 * i)));
    }
}
