using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Text.Json;
using SharpLink.Abstractions;
using SharpLink.Client;
using SharpLink.Runtime;
using SharpLink.Sdk;
using SharpLink.Server;

namespace SharpLink.Benchmarks;

internal static class Program
{
    private const int Warm = 32768;
    private const int RawCount = 327680;
    private const int LatencyBlock = 131072;
    private const int Blocks = 3;
    private const int SmokeCount = 64;
    private const string RejectionMessage = "The configured endpoint admission policy rejected the endpoint.";

    public static async Task Main(string[] args)
    {
        var smoke = args is ["--smoke"];
        if (!OperatingSystem.IsWindows() || !smoke &&
            (args is not ["--peer", _] || Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
             Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted"))
            throw new InvalidOperationException("Use --smoke for functional verification; only GitHub-hosted Windows may measure.");

        using var process = Process.GetCurrentProcess();
        var available = process.ProcessorAffinity.ToInt64();
        if (!smoke)
        {
            var mask = long.Parse(args[1], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
            if (mask <= 0 || (mask & (mask - 1)) != 0 || (available & mask) != mask)
                throw new InvalidOperationException("Expected one allowed hosted logical CPU.");
            process.ProcessorAffinity = (nint)mask;
            process.Refresh();
            if (process.ProcessorAffinity.ToInt64() != mask)
                throw new InvalidOperationException("Could not pin to the selected hosted logical CPU.");
        }
        var affinity = process.ProcessorAffinity.ToInt64();
        long[] samples = smoke ? [] : new long[Blocks * LatencyBlock];
        var service = new NeverCalledService();
        var admission = new RejectingAdmission();
        var serverBuilder = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .UseHeartbeat(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(20));
        serverBuilder.ReplaceService<IR06Terminal>(service);
        var port = ((IPEndPoint)serverBuilder.Transport!.LocalEndPoint!).Port;
        await using var server = (SharpLinkServer)serverBuilder.Build();
        await server.StartAsync().ConfigureAwait(false);
        await using var client = (SharpLinkClient)SharpClientBuilder.Create()
            .UseEndpoint(new SharpLinkEndpoint { Id = "local-rejection", Address = new SharpLinkTcpAddress("127.0.0.1", port) },
                SharpLinkTransportFactories.Sockets())
            .UseHeartbeat(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(20))
            .UseRequestTimeout(TimeSpan.FromSeconds(30)).UseEndpointAdmission(admission)
            .UseRetry(o => { o.MaxAttempts = 2; o.InitialBackoff = o.MaxBackoff = TimeSpan.Zero; o.JitterRatio = 0; })
            .Build();
        await client.ConnectAsync().ConfigureAwait(false);
        var proxy = client.CreateProxy<IR06Terminal>();
        await proxy.PrepareAsync(TimeSpan.FromSeconds(10), CancellationToken.None).ConfigureAwait(false);
        var selector = client.GetVersionConnections().Single();
        if (!selector.TryGetConnection(out var owner))
            throw new InvalidOperationException("No prepared physical connection.");
        var session = selector.ObservedSession?.PhysicalSessionId ?? Guid.Empty;
        if (session == Guid.Empty)
            throw new InvalidOperationException("No prepared physical session.");
        if (client.GetTelemetryDetailPolicySnapshot().Mode != SharpLinkTelemetryDetailMode.Detailed ||
            SharpLinkTelemetry.ClientActivitySource.HasListeners())
            throw new InvalidOperationException("Expected default telemetry with no sampled attempt activity.");

        var allTerminals = 0;
        var warm = smoke ? SmokeCount : Warm;
        Verify(await CallsAsync(proxy.Service, warm, null, 0).ConfigureAwait(false), warm);
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            Phase = "ready", Pid = process.Id, PhysicalSession = session, Warm = warm,
            Runtime = RuntimeInformation.FrameworkDescription, Gc = GCSettings.IsServerGC,
            Arch = RuntimeInformation.ProcessArchitecture.ToString(), Processors = Environment.ProcessorCount,
            Affinity = affinity, AllowedAffinity = available, Frequency = Stopwatch.Frequency
        }));

        var ordinal = 0;
        while (await Console.In.ReadLineAsync().ConfigureAwait(false) is { } command && command != "quit")
        {
            if (command != (smoke ? "verify" : "measure"))
                throw new InvalidOperationException("Unexpected peer command.");
            var startTerminals = allTerminals;
            ordinal++;
            if (smoke)
            {
                Verify(await CallsAsync(proxy.Service, SmokeCount, null, 0).ConfigureAwait(false), SmokeCount);
                Console.WriteLine(JsonSerializer.Serialize(new
                {
                    Phase = "cell", PhysicalSession = session, Ordinal = ordinal, StartTerminals = startTerminals,
                    OwnerUnchangedAndDrained = true, Totals = ReadTotals()
                }));
                continue;
            }

            var raw = new Window[Blocks];
            for (var i = 0; i < raw.Length; i++)
            {
                var gen0 = GC.CollectionCount(0);
                var gen1 = GC.CollectionCount(1);
                var gen2 = GC.CollectionCount(2);
                var cpuBefore = Cpu(process);
                var bytesBefore = GC.GetTotalAllocatedBytes(precise: true);
                var start = Stopwatch.GetTimestamp();
                var seen = await CallsAsync(proxy.Service, RawCount, null, 0).ConfigureAwait(false);
                Verify(seen, RawCount);
                var end = Stopwatch.GetTimestamp();
                var bytes = GC.GetTotalAllocatedBytes(precise: true) - bytesBefore;
                raw[i] = new(seen, end - start, Cpu(process) - cpuBefore, bytes,
                    admission.Acquired, admission.Reported, service.Calls,
                    GC.CollectionCount(0) - gen0, GC.CollectionCount(1) - gen1, GC.CollectionCount(2) - gen2);
            }

            // Keep every sample from the three equivalent time blocks. Compute the cell tail
            // from their union, not from averaged block percentiles or selected blocks.
            var tails = new Tail[Blocks];
            for (var i = 0; i < tails.Length; i++)
            {
                var offset = i * LatencyBlock;
                Verify(await CallsAsync(proxy.Service, LatencyBlock, samples, offset).ConfigureAwait(false), LatencyBlock);
            }
            for (var i = 0; i < tails.Length; i++)
                tails[i] = ReadTail(samples, i * LatencyBlock, LatencyBlock);
            var tail = ReadTail(samples, 0, samples.Length);
            process.Refresh();
            if (process.ProcessorAffinity.ToInt64() != affinity)
                throw new InvalidOperationException("The peer lost its CPU affinity.");
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                Phase = "cell", PhysicalSession = session, Ordinal = ordinal, StartTerminals = startTerminals,
                OwnerUnchangedAndDrained = true, Raw = raw, Tail = tail, TailBlocks = tails, Totals = ReadTotals()
            }));
        }

        object ReadTotals() => new { Terminals = allTerminals, admission.Acquired, admission.Reported, ServerCalls = service.Calls };

        void Verify(int count, int expected)
        {
            allTerminals += count;
            if (count != expected || admission.Acquired != 2 * allTerminals ||
                admission.Reported != 0 || service.Calls != 0 ||
                selector.ObservedSession?.PhysicalSessionId != session || !selector.TryGetConnection(out var current) ||
                !ReferenceEquals(current, owner) || !owner.CanAcceptCalls || owner.CallAdmissionReservationCount != 0 ||
                ((ISharpLinkClientDrainInspector)client).ActiveCallCount != 0 || client.ActiveClientCallCount != 0 ||
                server.ActiveCallCountForDiagnostics != 0 || server.PendingCallAdmissionsForDiagnostics != 0 ||
                owner.Session.QueuedSendBytes != 0 || !owner.Session.HasPendingSendPumpIdleWait)
                throw new InvalidOperationException("Wrong terminal/lease/wire counts or the prepared connection failed to drain.");
        }
    }

    private static async Task<int> CallsAsync(IR06Terminal service, int count, long[]? latency, int offset)
    {
        var terminals = 0;
        for (var i = 0; i < count; i++)
        {
            var start = latency is null ? 0 : Stopwatch.GetTimestamp();
            try { _ = await service.EchoAsync(i).ConfigureAwait(false); }
            catch (SharpLinkException e) when (e.Code == SharpLinkErrorCode.Unavailable && e.Message == RejectionMessage)
            {
                if (latency is not null)
                    latency[offset + i] = Stopwatch.GetTimestamp() - start;
                terminals++;
                continue;
            }
            throw new InvalidOperationException("Expected a local Unavailable terminal.");
        }
        return terminals;
    }

    private static long Cpu(Process process) { process.Refresh(); return process.TotalProcessorTime.Ticks; }

    private static Tail ReadTail(long[] ticks, int offset, int count)
    {
        Array.Sort(ticks, offset, count);
        return new(count, ticks[offset + (int)Math.Ceiling(count * 0.99) - 1], ticks[offset + (int)Math.Ceiling(count * 0.999) - 1]);
    }

    private readonly record struct Tail(int N, long P99, long P999);
    private readonly record struct Window(int N, long WallTicks, long CpuTicks, long Bytes,
        int CumulativeAcquires, int CumulativeReports, int CumulativeServerCalls, int Gen0, int Gen1, int Gen2);
}

internal sealed class RejectingAdmission : ISharpLinkEndpointAdmissionPolicy
{
    internal int Acquired, Reported;
    public SharpLinkEndpointAdmissionDecision TryAcquire(in SharpLinkEndpointCandidate endpoint, in RpcMethodDescriptor method)
    {
        Acquired++;
        return new(false, 0, null);
    }
    public void Report(in SharpLinkEndpointOutcome outcome, long token) => Reported++;
}

[RpcContract]
public interface IR06Terminal : IService
{
    [Idempotent, NonCancellable] ValueTask<int> EchoAsync(int value);
}

[RpcService]
public sealed class NeverCalledService : IR06Terminal
{
    internal int Calls;
    public ValueTask<int> EchoAsync(int value)
    {
        Interlocked.Increment(ref Calls);
        return new(value);
    }
}
