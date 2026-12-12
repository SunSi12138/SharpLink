using System;
using System.Collections.Generic;
using System.Diagnostics.Tracing;
using System.Linq;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;

namespace SharpLink.Benchmarks;

internal static class RpcAllocationBaselineRunner
{
#if SHARPLINK_RELEASE_BUILD
    private const string BuildConfiguration = "Release";
#else
    private const string BuildConfiguration = "NonRelease";
#endif
    private const int WarmupPerWorker = 4096;
    private const int InjectedBytesPerControlOperation = 512;
    private const string Pass = "PASS";
    private const string Fail = "FAIL";
    private const string Inconclusive = "INCONCLUSIVE";

    internal static async Task RunAsync(string[] args)
    {
        var options = Options.Parse(args);
        var report = new Report(options);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(options.Output))!);
        try
        {
#if !SHARPLINK_RELEASE_BUILD
            throw new InvalidOperationException("Build in Release to capture comparable allocation evidence.");
#else
            if (!RuntimeFeature.IsDynamicCodeCompiled || Environment.Version.Major != 10)
                throw new InvalidOperationException("This baseline profile is qualified only for .NET 10 JIT.");

            var profile = options.Profile;
            await using var fixture = await RpcAllocationBaselineFixture.CreateAsync(
                    options.Concurrency, profile == "pending-timed", profile != "sync-untimed", options.Transport)
                .ConfigureAwait(false);
            await using var workers = new RpcAllocationBaselineWorkers(fixture.Rpc, options.Concurrency);
            report.PhysicalSession = fixture.PhysicalSession;
            report.ClientTransport = fixture.ClientTransport;
            report.ServerTransport = fixture.ServerTransport;
            // Attach after Prepare so every measured call uses the registered identity.
            using var meter = new RpcAllocationMeterWitness(options.MeterEnabled);
            report.MeterInstrumentCount = meter.InstrumentCount;
            Measure(options, fixture, workers, report, meter);
#endif
        }
        catch (Exception exception)
        {
            report.Error = exception.ToString();
        }

        report.Receipt = report.Error is null ? report.Receipt : Inconclusive;
        if (report.Error is not null)
            report.StrictZero = Inconclusive;
        var json = JsonSerializer.Serialize(report, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = true
        });
        File.WriteAllText(options.Output, json + Environment.NewLine);
        Console.WriteLine($"Receipt {report.Receipt}; strict zero {report.StrictZero}. {options.Output}");
        if (report.Error is not null)
            Console.Error.WriteLine(report.Error);
        if (report.Receipt != Pass || (options.RequireZero && report.StrictZero != Pass))
            Environment.ExitCode = 1;
    }

    private static void Measure(
        Options options, RpcAllocationBaselineFixture fixture, RpcAllocationBaselineWorkers workers, Report report,
        RpcAllocationMeterWitness meter)
    {
        // Codegen, thread-pool worker startup, first-touch pools and coordinator signals are cold.
        // Warm each control mode before recording. Do not subtract warm-up or idle values.
        var warmRpc = MeasureWindow(fixture, workers, WarmupPerWorker, "rpc", options, meter);
        var warmControl = MeasureWindow(fixture, workers, 128, "harness", options, meter);
        if (!options.TraceOnly)
        {
            var warmInjection = MeasureWindow(fixture, workers, 128, "injected-tail", options, meter);
            if (!warmInjection.Valid)
                throw new InvalidOperationException($"Allocation control did not work in warm-up: {warmInjection}");
        }
        if (!warmRpc.Valid || !warmControl.Valid)
            throw new InvalidOperationException($"Warm-up failed: RPC {warmRpc}, harness {warmControl}");

        for (var i = 0; i < options.Repeats; i++)
        {
            // Both sizes independently have repeated observations to reveal fixed window overhead.
            foreach (var size in new[] { options.PerWorker, checked(options.PerWorker * 4) })
            {
                Add("harness", size);
                Add("rpc", size);
                if (!options.TraceOnly)
                    Add("injected-tail", size);
            }
        }

        if (options.TraceOnly)
        {
            report.Receipt = Pass;
            report.StrictZero = "NOT_QUALIFYING_TRACE";
            return;
        }

        report.Receipt = Pass;
        report.StrictZero = ClassifyStrictZero(report.Samples);

        void Add(string kind, int perWorker)
        {
            var sample = MeasureWindow(fixture, workers, perWorker, kind, options, meter);
            report.Samples.Add(sample);
            if (!sample.Valid)
                throw new InvalidOperationException($"Invalid {kind} window. See raw samples for counters and errors.");
        }
    }

    private static Sample MeasureWindow(
        RpcAllocationBaselineFixture fixture, RpcAllocationBaselineWorkers workers,
        int perWorker, string kind, Options options, RpcAllocationMeterWitness meter)
    {
        var rpc = kind == "rpc";
        var inject = kind == "injected-tail";
        var requested = checked(perWorker * options.Concurrency);
        var before = fixture.WaitUntilDrained();
        var counts = fixture.CaptureHandlerCounts();
        var meterBefore = meter.Capture();
        if (options.TraceOnly)
            TraceMarkers.Log.Boundary(kind, requested, "start");
        var start = GC.GetTotalAllocatedBytes(precise: true);
        var result = workers.RunWindow(perWorker, rpc);
        var logical = GC.GetTotalAllocatedBytes(precise: true);
        if (options.TraceOnly)
            TraceMarkers.Log.Boundary(kind, requested, "logical");
        if (inject)
        {
            for (var i = 0; i < requested; i++)
                RpcAllocationBaselineWorkers.InjectTailAllocation(InjectedBytesPerControlOperation);
        }
        var tail = fixture.WaitUntilDrained();
        var drained = GC.GetTotalAllocatedBytes(precise: true);
        if (options.TraceOnly)
            TraceMarkers.Log.Boundary(kind, requested, "drained");
        var actual = fixture.CaptureHandlerCounts().Since(counts);

        var expectedCalls = rpc ? requested : 0;
        var expectedPending = rpc && options.Profile == "pending-timed" ? requested : 0;
        var meterReceipt = meter.Capture().Since(meterBefore);
        var meterValid = meter.IsValidMode() && meterReceipt.Matches(options.MeterEnabled ? expectedCalls : 0);
        return new(kind, requested, result.Completed, result.ClientPendingObserved, actual, before, tail,
            start, logical, drained, result.Error?.ToString(), meterReceipt, meterValid,
            meterValid && before.IsDrained && tail.IsDrained && result.Error is null && result.Completed == requested &&
            actual.Calls == expectedCalls && actual.Registered == expectedPending &&
            actual.Published == expectedPending && actual.Consumed == expectedPending &&
            start <= logical && logical <= drained &&
            (!inject || drained - logical >= (long)requested * InjectedBytesPerControlOperation));
    }

    private static string ClassifyStrictZero(List<Sample> samples)
    {
        // This exact policy is exercised by the positive controls. A baseline is not a zero
        // certification: no limit/median/rounding or arbitrary subtraction yields a PASS here.
        if (!samples.Any(s => s.Kind == "injected-tail") ||
            !samples.Where(s => s.Kind == "injected-tail").All(s => s.Valid && !s.StrictZeroCandidate) ||
            !samples.Any(s => s.Kind == "harness") || !samples.Any(s => s.Kind == "rpc") ||
            !samples.Where(s => s.Kind == "harness").All(s => s.StrictZeroCandidate))
            return Inconclusive;

        return samples.Where(s => s.Kind == "rpc").All(s => s.StrictZeroCandidate) ? Pass : Fail;
    }


    private sealed record Options(string Output, string Profile, int Concurrency,
        int Repeats, int PerWorker, bool TraceOnly, bool RequireZero, bool MeterEnabled, string Transport)
    {
        internal static Options Parse(string[] args)
        {
            string? output = null;
            var profile = "sync-timed";
            var concurrency = 8;
            var repeats = 3;
            var perWorker = 4096;
            var trace = false;
            var zero = false;
            var meter = "off";
            var transport = "tcp";
            for (var i = 0; i < args.Length; i++)
            {
                string Next() => ++i < args.Length ? args[i] : throw new ArgumentException("Missing option value.");
                switch (args[i])
                {
                    case "--output": output = Next(); break;
                    case "--profile": profile = Next(); break;
                    case "--concurrency": concurrency = int.Parse(Next(), System.Globalization.CultureInfo.InvariantCulture); break;
                    case "--repeats": repeats = int.Parse(Next(), System.Globalization.CultureInfo.InvariantCulture); break;
                    case "--per-worker": perWorker = int.Parse(Next(), System.Globalization.CultureInfo.InvariantCulture); break;
                    case "--trace-only": trace = true; break;
                    case "--require-zero": zero = true; break;
                    case "--transport": transport = Next(); break;
                    case "--meter": meter = Next(); break;
                    default: throw new ArgumentException($"Unknown M01 argument: {args[i]}");
                }
            }

            if (string.IsNullOrWhiteSpace(output) || profile is not ("sync-timed" or "pending-timed" or "sync-untimed") ||
                concurrency is not (1 or 8) || repeats is < 2 or > 10 ||
                perWorker is < 128 or > 8192 || (trace && zero) || meter is not ("off" or "on"))
                throw new ArgumentException("Require --output, profile sync-timed/pending-timed/sync-untimed, " +
                    "concurrency 1 or 8, repeats 2–10, per-worker 128–8192, --meter off/on, and only one decision mode.");
            if (transport != "tcp" &&
                (transport is not ("sharedmemory" or "namedpipe" or "uds") || profile != "sync-untimed" || concurrency != 1))
                throw new ArgumentException("Local IPC transports require sync-untimed, concurrency 1.");
            return new(output, profile, concurrency, repeats, perWorker, trace, zero, meter == "on", transport);
        }
    }

    private sealed class Report(Options options)
    {
        public int SchemaVersion => 2;
        public string Profile => options.Profile;
        public string Framework => RuntimeInformation.FrameworkDescription;
        public string RuntimePatch => Environment.Version.ToString();
        public string Configuration => BuildConfiguration;
        public string OperatingSystem => RuntimeInformation.OSDescription;
        public string Architecture => RuntimeInformation.ProcessArchitecture.ToString();
        public int LogicalProcessors => Environment.ProcessorCount;
        public bool ServerGc => GCSettings.IsServerGC;
        public string GcLatencyMode => GCSettings.LatencyMode.ToString();
        public bool Jit => RuntimeFeature.IsDynamicCodeCompiled;
        public string Transport => options.Transport == "tcp" ? "tcp-loopback-same-process" : options.Transport + "-same-process";
        public string? ClientTransport { get; set; }
        public string? ServerTransport { get; set; }
        public string Shape => "prepared-generated-unary-int32-int32-to-int32";
        public string RuntimeProfile => "Balanced";
        public string Features => "static registration; no caller cancellation, retry policy, compression, " +
            "custom admission, interceptors, Activity listeners, or exporters";
        public string MeterMode => options.MeterEnabled ? "on" : "off";
        public int MeterInstrumentCount { get; set; }
        public string MeterObserver => options.MeterEnabled
            ? "all SharpLink instruments subscribed; allocation-free call measurement witness; no observable polling"
            : "no enabled SharpLink instruments";
        public string Scope => "process-wide allocation including both peers, reusable workers and runtime";
        public bool CooperativeCancellation => false;
        public int? DeadlineSeconds => options.Profile == "sync-untimed" ? null : 30;
        public string Heartbeat => "10m interval / 20m timeout";
        public int Concurrency => options.Concurrency;
        public int RepetitionsPerWindowSize => options.Repeats;
        public int[] OperationsPerWorker => [options.PerWorker, options.PerWorker * 4];
        public int WarmupOperationsPerWorker => WarmupPerWorker;
        public string AllocationCounter => "GC.GetTotalAllocatedBytes(precise: true)";
        public int InjectedBytesPerOperation => options.TraceOnly ? 0 : InjectedBytesPerControlOperation;
        public bool TraceOnly => options.TraceOnly;
        public Guid PhysicalSession { get; set; }
        public string Receipt { get; set; } = Inconclusive;
        public string StrictZero { get; set; } = Inconclusive;
        public string? Error { get; set; }
        public List<Sample> Samples { get; } = [];
    }

    [EventSource(Name = "SharpLink-M01-Allocation")]
    private sealed class TraceMarkers : EventSource
    {
        internal static readonly TraceMarkers Log = new();

        [Event(1)]
        public void Boundary(string kind, int operations, string boundary) => WriteEvent(1, kind, operations, boundary);
    }

    private sealed record Sample(string Kind, int Requested, int Completed, int ClientPendingObserved,
        HandlerCounts HandlerCounts, RpcAllocationBaselineFixture.DrainState Initial,
        RpcAllocationBaselineFixture.DrainState Final, long StartAllocatedBytes, long LogicalAllocatedBytes,
        long DrainedAllocatedBytes, string? WorkerError, RpcMeterReceipt MeterReceipt, bool MeterValid, bool Valid)
    {
        public long LogicalBytes => LogicalAllocatedBytes - StartAllocatedBytes;
        public long TailBytes => DrainedAllocatedBytes - LogicalAllocatedBytes;
        public long TotalBytes => DrainedAllocatedBytes - StartAllocatedBytes;
        public bool StrictZeroCandidate => Valid && TotalBytes == 0;
    }
}
