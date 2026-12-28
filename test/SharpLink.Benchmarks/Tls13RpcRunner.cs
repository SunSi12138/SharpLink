using System;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Text.Json;
using System.Threading.Tasks;
using SharpLink.Abstractions;
using SharpLink.Client;
using SharpLink.Runtime;
using SharpLink.Server;
using SharpLink.Testing;

namespace SharpLink.Benchmarks;

// Example: --tls13-rpc mtls 8 16384 writes balanced writes.json
// Repeat with "timing" and a fresh file for process CPU, managed allocations and RPC latency.
// LowLatency is a per-frame control. Compare revisions within the same profile and mode.
// A run owns one prepared generated RPC connection. Only UseTcp produces timings.
internal static class Tls13RpcRunner
{
    private const int Warmup = 4096;

    internal static async Task RunAsync(string[] args)
    {
        if (args.Length != 6 || args[0] is not ("tls" or "mtls") ||
            !int.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out var workers) ||
            workers is not (1 or 8 or 16 or 32 or 64) ||
            !int.TryParse(args[2], NumberStyles.None, CultureInfo.InvariantCulture, out var operations) ||
            operations is < 128 or > 1_000_000 || operations % workers != 0 ||
            args[3] is not ("timing" or "writes") || args[4] is not ("balanced" or "low-latency"))
            throw new ArgumentException("Usage: --tls13-rpc <tls|mtls> <1|8|16|32|64> <operations divisible by concurrency> " +
                "<timing|writes> <balanced|low-latency> <output-json>");
        RequireRelease();
        var mutual = args[0] == "mtls";
        var profile = args[4] == "balanced" ? SharpLinkPerformanceProfile.Balanced : SharpLinkPerformanceProfile.LowLatency;
        using var certificates = new Tls13TestCertificates();
        var serverOptions = certificates.ServerOptions(mutual);
        var clientOptions = certificates.ClientOptions(mutual ? certificates.Client : null);
        var service = new RpcAllocationBaselineService(workers, suspend: false);
        var serverBuilder = SharpLinkServerBuilder.Create()
            .UseRuntime(options => options.PerformanceProfile = profile)
            .UseHeartbeat(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(20));
        serverBuilder.ReplaceService<IRpcAllocationBaseline>(service);
        var clientBuilder = SharpLinkClientBuilder.Create()
            .UseRuntime(options => options.PerformanceProfile = profile)
            .UseHeartbeat(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(20))
            .DisableRequestTimeout();

        using var probe = args[3] == "writes" ? new Tls13WriteProbe() : null;
        if (probe is null)
        {
            serverBuilder.UseTcp(0, serverOptions, IPAddress.Loopback);
            var port = ((IPEndPoint)serverBuilder.Transport!.LocalEndPoint!).Port;
            clientBuilder.UseTcp(IPAddress.Loopback.ToString(), port, clientOptions);
        }
        else
        {
            probe.Configure(serverBuilder, clientBuilder, serverOptions, clientOptions);
        }

        await using var server = (SharpLinkServer)serverBuilder.Build();
        await using var client = (SharpLinkClient)clientBuilder.Build();
        IRpcAllocationBaseline rpc;
        using (var startup = new CancellationTokenSource(TimeSpan.FromSeconds(20)))
        {
            await server.StartAsync(startup.Token).ConfigureAwait(false);
            await client.ConnectAsync(startup.Token).ConfigureAwait(false);
            rpc = await BenchmarkEnvironment.PrepareServiceAsync<IRpcAllocationBaseline>(client, startup.Token)
                .ConfigureAwait(false);
        }

        var selector = client.GetVersionConnections().Single();
        var registry = Registry(server);
        var peer = registry.SnapshotActive().Single();
        if (!selector.TryGetConnection(out var connection) ||
            selector.ObservedSession is not { } session || session.PhysicalSessionId != peer.VersionSessionIdentity)
            throw new InvalidOperationException("Prepared peers do not share one physical session.");
        var cipher = CheckSecurity(connection.Session, peer.Session, certificates, mutual);
        await RunWindowAsync(rpc, workers, Warmup, probe is null ? new long[Warmup] : null).ConfigureAwait(false);
        RequireDrain(client, server, connection, peer, registry);
        var before = service.GetCounts();
        if (before.Calls != Warmup)
            throw new InvalidOperationException("Unexpected number of warmup calls.");

        object? timing = null;
        object? writes = null;
        if (probe is null)
        {
            var samples = new long[operations];
            using var process = Process.GetCurrentProcess();
            var cpuStart = process.TotalProcessorTime.Ticks;
            // Include both endpoints, runtime activity and worker/task setup through logical
            // completion. Keep the CPU queries, drain checks and sample processing outside.
            var allocatedStart = GC.GetTotalAllocatedBytes(precise: true);
            var start = Stopwatch.GetTimestamp();
            await RunWindowAsync(rpc, workers, operations, samples).ConfigureAwait(false);
            var elapsed = Stopwatch.GetTimestamp() - start;
            var allocatedEnd = GC.GetTotalAllocatedBytes(precise: true);
            var cpu = process.TotalProcessorTime.Ticks - cpuStart;
            RequireDrain(client, server, connection, peer, registry);
            if (elapsed <= 0 || cpu < 0)
                throw new InvalidOperationException("Invalid process timing.");
            if (allocatedStart < 0 || allocatedEnd <= allocatedStart)
                throw new InvalidOperationException("Expected process allocations from at least the worker tasks.");
            var processAllocatedBytes = allocatedEnd - allocatedStart;
            var ordered = samples.Order().ToArray();
            timing = new
            {
                frequency = Stopwatch.Frequency,
                elapsedTicks = elapsed,
                processCpuTimeSpanTicks = cpu,
                allocationCounter = "GC.GetTotalAllocatedBytes(precise: true)",
                allocationWindow = "worker-launch-through-logical-completion",
                processAllocatedBytesStart = allocatedStart,
                processAllocatedBytesEnd = allocatedEnd,
                processAllocatedBytes,
                processAllocatedBytesPerRpc = (double)processAllocatedBytes / operations,
                operationsPerSecond = operations * (double)Stopwatch.Frequency / elapsed,
                p50Ticks = ordered[(operations * 50 - 1) / 100],
                p95Ticks = ordered[(operations * 95 - 1) / 100],
                p99Ticks = ordered[(operations * 99 - 1) / 100],
                latencyTicks = samples
            };
        }
        else
        {
            probe.Start();
            await RunWindowAsync(rpc, workers, operations, null).ConfigureAwait(false);
            RequireDrain(client, server, connection, peer, registry);
            writes = probe.Capture();
        }
        var completed = service.GetCounts().Since(before);
        if (completed.Calls != operations)
            throw new InvalidOperationException("Unexpected number of service calls.");

        using var output = new FileStream(args[5], FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        JsonSerializer.Serialize(output, new
        {
            schemaVersion = 2,
            commit = Environment.GetEnvironmentVariable("SHARPLINK_BENCHMARK_SHA") ?? "unknown",
            framework = RuntimeInformation.FrameworkDescription,
            operatingSystem = RuntimeInformation.OSDescription,
            architecture = RuntimeInformation.ProcessArchitecture.ToString(),
            processors = Environment.ProcessorCount,
            configuration = "Release",
            transport = "tcp-loopback-same-process",
            shape = "prepared-generated-unary-int32-int32-to-int32",
            tlsProtocol = nameof(SslProtocols.Tls13),
            mutualAuthentication = mutual,
            cipher,
            physicalSession = session.PhysicalSessionId,
            sameSessionDrained = true,
            mode = args[3],
            runtimeProfile = profile.ToString(),
            concurrency = workers,
            warmupOperations = Warmup,
            operations = completed.Calls,
            timing,
            writes
        }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
    }

    private static void RequireRelease()
    {
#if !SHARPLINK_RELEASE_BUILD
        throw new InvalidOperationException("TLS RPC evidence requires a Release build.");
#endif
    }

    private static Task RunWindowAsync(IRpcAllocationBaseline rpc, int workers, int operations, long[]? latency)
    {
        var tasks = new Task[workers];
        for (var worker = 0; worker < workers; worker++)
            tasks[worker] = RunWorkerAsync(rpc, worker, operations / workers, latency);
        return Task.WhenAll(tasks).WaitAsync(TimeSpan.FromMinutes(3));
    }

    private static async Task RunWorkerAsync(IRpcAllocationBaseline rpc, int worker, int count, long[]? latency)
    {
        var end = (worker + 1) * count;
        for (var i = worker * count; i < end; i++)
        {
            var start = latency is null ? 0 : Stopwatch.GetTimestamp();
            var value = await rpc.AddAsync(worker, i).ConfigureAwait(false);
            if (latency is not null)
                latency[i] = Stopwatch.GetTimestamp() - start;
            if (value != worker + i)
                throw new InvalidOperationException("Incorrect unary response.");
        }
    }

    // Observe the real authenticated streams after Prepare. A request for client credentials
    // alone does not establish that a client actually presented the expected certificate.
    private static string CheckSecurity(RpcSession client, RpcSession server, Tls13TestCertificates certificates, bool mutual)
    {
        var outbound = StreamOf((TlsStreamTransportConnection)Transport(client));
        var inbound = StreamOf((TlsStreamTransportConnection)Transport(server));
        if (!outbound.IsAuthenticated || !inbound.IsAuthenticated || !outbound.IsEncrypted || !inbound.IsEncrypted ||
            outbound.SslProtocol != SslProtocols.Tls13 || inbound.SslProtocol != SslProtocols.Tls13 ||
            outbound.NegotiatedCipherSuite != inbound.NegotiatedCipherSuite ||
            outbound.IsMutuallyAuthenticated != mutual || inbound.IsMutuallyAuthenticated != mutual ||
            !Tls13TestCertificates.Matches(outbound.RemoteCertificate, certificates.Server) ||
            (mutual ? !Tls13TestCertificates.Matches(inbound.RemoteCertificate, certificates.Client)
                : inbound.RemoteCertificate is not null))
            throw new AuthenticationException("The negotiated TLS version or peer identities differ from the workload.");
        return outbound.NegotiatedCipherSuite.ToString();
    }

    private static void RequireDrain(SharpLinkClient client, SharpLinkServer server, ClientConnection connection,
        ServerConnectionState peer, ServerConnectionRegistry registry)
    {
        var start = Stopwatch.GetTimestamp();
        var spin = new SpinWait();
        while (true)
        {
            if (client.ReadyConnectionCount != 1 || !connection.CanAcceptCalls ||
                !registry.TryGetValue(peer.Session.Id, out var current) || !ReferenceEquals(current, peer) ||
                peer.LifecycleState != ServerConnectionLifecycleState.Ready || !peer.Session.CanAcceptCalls)
                throw new InvalidOperationException("The initial physical session was lost.");
            if (((ISharpLinkClientDrainInspector)client).ActiveCallCount == 0 &&
                connection.ActiveCallCount == 0 && connection.CallAdmissionReservationCount == 0 &&
                server.ActiveCallCountForDiagnostics == 0 && server.PendingCallAdmissionsForDiagnostics == 0 &&
                peer.ActiveCalls == 0 && peer.CallCancellations.Count == 0 &&
                connection.Session.QueuedSendBytes == 0 && connection.Session.HasPendingSendPumpIdleWait &&
                peer.Session.QueuedSendBytes == 0 && peer.Session.HasPendingSendPumpIdleWait)
                return;
            if (Stopwatch.GetElapsedTime(start) >= TimeSpan.FromSeconds(5))
                throw new TimeoutException("TLS RPC activity did not physically drain.");
            spin.SpinOnce();
        }
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_connectionRegistry")]
    private static extern ref ServerConnectionRegistry Registry(SharpLinkServer server);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_transport")]
    private static extern ref ITransportConnection Transport(RpcSession session);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_stream")]
    private static extern ref SslStream StreamOf(TlsStreamTransportConnection connection);
}
