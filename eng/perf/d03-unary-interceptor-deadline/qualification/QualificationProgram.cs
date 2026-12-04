using System;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;

namespace SharpLink.Benchmarks;

internal static class QualificationProgram
{
    private const int TotalMeasured = 65_536;
    private const int TotalWarmup = 32_768;
    private const int ControlPerWorker = 128;
    private const int InjectedBytes = 512;

    public static async Task<int> Main(string[] args)
    {
        if (args.Length != 6)
            throw new ArgumentException("transport concurrency meter profile revision output");
        var transport = args[0];
        var concurrency = int.Parse(args[1], CultureInfo.InvariantCulture);
        var meterEnabled = args[2] == "on";
        var profile = args[3];
        if (transport is not ("tcp" or "sharedmemory") || concurrency is not (1 or 8 or 32 or 128) ||
            args[2] is not ("off" or "on") || profile is not ("pending-timed" or "sync-timed" or "sync-untimed") ||
            args[4].Length != 40)
            throw new ArgumentException("invalid qualification cell");

        var pending = profile == "pending-timed";
        var timed = profile != "sync-untimed";
        var perWorker = TotalMeasured / concurrency;
        var warm = TotalWarmup / concurrency;
        var output = Path.GetFullPath(args[5]);
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        var measurements = new Window[2];
        var controls = new Window[2];
        var injections = new Window[2];
        var latency = new Percentiles[2];
        var heap = new HeapReceipt[4];
        var physicalSession = Guid.Empty;
        var meterCount = 0;

        try
        {
            await using (var fixture = await RpcAllocationBaselineFixture.CreateAsync(concurrency, pending, timed,
                sharedMemory: transport == "sharedmemory").ConfigureAwait(false))
            {
                physicalSession = fixture.PhysicalSession;
                await using var workers = new RpcAllocationBaselineWorkers(fixture.Rpc, concurrency, perWorker);
                using var meter = new RpcAllocationMeterWitness(meterEnabled);
                meterCount = meter.InstrumentCount;
                // Warm real generated transport, no-RPC control and the measurement plumbing.
                _ = Measure(fixture, workers, meter, warm, concurrency, true, false, pending, meterEnabled, false);
                _ = Measure(fixture, workers, meter, ControlPerWorker, concurrency, false, false, pending, meterEnabled, false);
                _ = Measure(fixture, workers, meter, ControlPerWorker, concurrency, false, true, pending, meterEnabled, false);
                heap[0] = Heap(fixture);
                _ = Measure(fixture, workers, meter, warm, concurrency, true, false, pending, meterEnabled, false);
                for (var i = 0; i < measurements.Length; i++)
                {
                    controls[i] = Measure(fixture, workers, meter, perWorker, concurrency, false, false,
                        pending, meterEnabled, false);
                    measurements[i] = Measure(fixture, workers, meter, perWorker, concurrency, true, false,
                        pending, meterEnabled, false);
                    injections[i] = Measure(fixture, workers, meter, ControlPerWorker, concurrency, false, true,
                        pending, meterEnabled, false);
                }
                heap[1] = Heap(fixture);

                // Distinct diagnostic windows; timestamps and sorting are NOT used
                // to qualify the raw allocation measurements above.
                _ = Measure(fixture, workers, meter, warm, concurrency, true, false, pending, meterEnabled, true);
                for (var i = 0; i < latency.Length; i++)
                {
                    _ = Measure(fixture, workers, meter, perWorker, concurrency, true, false,
                        pending, meterEnabled, true);
                    var samples = workers.CopyLatencyTicks(perWorker);
                    if (samples.Length != TotalMeasured || samples.Any(x => x <= 0))
                        throw new InvalidOperationException("missing per-RPC latency");
                    // Raw worker-order samples for independent percentile recomputation.
                    using (var ticks = new BinaryWriter(File.Create(output + ".latency-" + i + ".bin")))
                        foreach (var sample in samples)
                            ticks.Write(sample);
                    Array.Sort(samples);
                    double Quantile(double q) => samples[(int)Math.Ceiling(q * samples.Length) - 1] *
                        (1_000_000.0 / Stopwatch.Frequency);
                    latency[i] = new(samples.Length, Quantile(.50), Quantile(.95), Quantile(.99), Quantile(.999));
                }
                heap[2] = Heap(fixture);
                // Optional isolated heap census, never used by the paired
                // performance matrix. Keep the real prepared peers alive.
                if (Environment.GetEnvironmentVariable("SHARPLINK_R7_HEAP_CENSUS") == "1")
                {
                    File.WriteAllText(output + ".heap-ready", Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
                    var started = Stopwatch.GetTimestamp();
                    while (!File.Exists(output + ".heap-release"))
                    {
                        if (Stopwatch.GetElapsedTime(started) > TimeSpan.FromMinutes(3))
                            throw new TimeoutException("heap census did not release the fixture");
                        await Task.Delay(100).ConfigureAwait(false);
                    }
                }
            }

            heap[3] = Heap(null);
            Directory.CreateDirectory(Path.GetDirectoryName(output)!);
            using var file = File.Create(output);
            using var writer = new Utf8JsonWriter(file, new JsonWriterOptions { Indented = true });
            writer.WriteStartObject();
            writer.WriteString("status", "VALID");
            writer.WriteString("revision", args[4]);
            writer.WriteString("transport", transport);
            writer.WriteString("profile", profile);
            writer.WriteString("meter", args[2]);
            writer.WriteString("framework", RuntimeInformation.FrameworkDescription);
            writer.WriteString("runtimePatch", Environment.Version.ToString());
            writer.WriteBoolean("jit", RuntimeFeature.IsDynamicCodeCompiled);
            writer.WriteBoolean("serverGc", GCSettings.IsServerGC);
            writer.WriteString("architecture", RuntimeInformation.ProcessArchitecture.ToString());
            writer.WriteString("physicalSession", physicalSession);
            writer.WriteNumber("meterInstrumentCount", meterCount);
            writer.WriteNumber("concurrency", concurrency);
            writer.WriteNumber("warmupTotal", TotalWarmup);
            writer.WriteNumber("stopwatchFrequency", Stopwatch.Frequency);
            WriteWindows(writer, "measurements", measurements);
            WriteWindows(writer, "controls", controls);
            WriteWindows(writer, "injections", injections);
            writer.WriteStartArray("latency");
            foreach (var item in latency)
            {
                writer.WriteStartObject();
                writer.WriteNumber("count", item.Count);
                writer.WriteNumber("p50Us", item.P50);
                writer.WriteNumber("p95Us", item.P95);
                writer.WriteNumber("p99Us", item.P99);
                writer.WriteNumber("p999Us", item.P999);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteStartArray("heap");
            foreach (var item in heap)
            {
                writer.WriteStartObject();
                writer.WriteNumber("liveBytes", item.LiveBytes);
                writer.WriteNumber("heapSizeBytes", item.HeapSize);
                writer.WriteNumber("fragmentedBytes", item.Fragmented);
                writer.WriteNumber("workingSet", item.WorkingSet);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
            writer.Flush();
            return 0;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(e);
            return 1;
        }
    }

    private static Window Measure(RpcAllocationBaselineFixture fixture, RpcAllocationBaselineWorkers workers,
        RpcAllocationMeterWitness meter, int perWorker, int concurrency, bool rpc, bool inject,
        bool pending, bool meterEnabled, bool recordLatency)
    {
        var requested = checked(perWorker * concurrency);
        var initial = fixture.WaitUntilDrained();
        if (!initial.IsDrained) throw new InvalidOperationException("initial physical drain");
        var handlers = fixture.CaptureHandlerCounts();
        var interceptorBefore = fixture.CaptureInterceptorCalls();
        var meterBefore = meter.Capture();
        using var process = Process.GetCurrentProcess();
        var cpuBefore = process.TotalProcessorTime.Ticks;
        var time = Stopwatch.GetTimestamp();
        var before = GC.GetTotalAllocatedBytes(precise: true);
        var result = workers.RunWindow(perWorker, rpc, recordLatency);
        var logical = GC.GetTotalAllocatedBytes(precise: true);
        if (inject)
            for (var i = 0; i < requested; i++)
                RpcAllocationBaselineWorkers.InjectTailAllocation(InjectedBytes);
        var final = fixture.WaitUntilDrained();
        var drained = GC.GetTotalAllocatedBytes(precise: true);
        var wall = Stopwatch.GetElapsedTime(time).TotalSeconds;
        process.Refresh();
        var cpu = process.TotalProcessorTime.Ticks - cpuBefore;
        var delta = fixture.CaptureHandlerCounts().Since(handlers);
        var hits = fixture.CaptureInterceptorCalls() - interceptorBefore;
        var expected = rpc ? requested : 0;
        var expectedPending = pending ? expected : 0;
        if (!final.IsDrained || result.Error is not null || result.Completed != requested ||
            delta.Calls != expected || delta.Registered != expectedPending ||
            delta.Published != expectedPending || delta.Consumed != expectedPending ||
            hits != expected || !meter.IsValidMode() ||
            !meter.Capture().Since(meterBefore).Matches(meterEnabled ? expected : 0) ||
            drained < logical || logical < before ||
            (inject && drained - logical < (long)requested * InjectedBytes))
            throw new InvalidOperationException("raw physical drain, handler, meter or injection witness failed",
                result.Error);
        return new(requested, drained - before, logical - before, drained - logical,
            wall, cpu, result.ClientPendingObserved, delta.Calls, hits,
            delta.Registered, delta.Published, delta.Consumed);
    }

    private static HeapReceipt Heap(RpcAllocationBaselineFixture? fixture)
    {
        if (fixture is not null && !fixture.WaitUntilDrained().IsDrained)
            throw new InvalidOperationException("heap snapshot requires physical drain");
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        var info = GC.GetGCMemoryInfo();
        using var process = Process.GetCurrentProcess();
        return new(GC.GetTotalMemory(forceFullCollection: false), info.HeapSizeBytes,
            info.FragmentedBytes, process.WorkingSet64);
    }

    private static void WriteWindows(Utf8JsonWriter writer, string name, Window[] windows)
    {
        writer.WriteStartArray(name);
        foreach (var w in windows)
        {
            writer.WriteStartObject();
            writer.WriteNumber("completed", w.Completed);
            writer.WriteNumber("bytes", w.Bytes);
            writer.WriteNumber("logicalBytes", w.Logical);
            writer.WriteNumber("tailBytes", w.Tail);
            writer.WriteNumber("seconds", w.Seconds);
            writer.WriteNumber("cpuTicks", w.CpuTicks);
            writer.WriteNumber("clientPending", w.ClientPending);
            writer.WriteNumber("handlerCalls", w.HandlerCalls);
            writer.WriteNumber("interceptorCalls", w.InterceptorCalls);
            writer.WriteNumber("registered", w.Registered);
            writer.WriteNumber("published", w.Published);
            writer.WriteNumber("consumed", w.Consumed);
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
    }

    private readonly record struct Window(int Completed, long Bytes, long Logical, long Tail,
        double Seconds, long CpuTicks, int ClientPending, int HandlerCalls, int InterceptorCalls,
        int Registered, int Published, int Consumed);
    private readonly record struct Percentiles(int Count, double P50, double P95, double P99, double P999);
    private readonly record struct HeapReceipt(long LiveBytes, long HeapSize, long Fragmented, long WorkingSet);
}
