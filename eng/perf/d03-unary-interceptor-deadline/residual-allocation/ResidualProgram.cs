using System;
using System.Diagnostics;
using System.Globalization;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;

namespace SharpLink.Benchmarks;

internal static class QualificationProgram
{
    private const int MaxMeasured = 67_108_864;
    private const int ControlPerWorker = 128;
    private const int InjectedBytes = 512;

    public static async Task<int> Main(string[] args)
    {
        if (args.Length != 9)
            throw new ArgumentException("transport concurrency meter profile revision output measured warmup postHeapWarmup");
        LatencyHistogram.ValidateLayout();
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
        var totalMeasured = int.Parse(args[6], CultureInfo.InvariantCulture);
        var totalWarmup = int.Parse(args[7], CultureInfo.InvariantCulture);
        var postHeapWarmup = int.Parse(args[8], CultureInfo.InvariantCulture);
        if (postHeapWarmup < totalWarmup || postHeapWarmup > totalMeasured ||
            postHeapWarmup % concurrency != 0)
            throw new ArgumentException("invalid post-heap warmup count");
        if (totalMeasured is < 1_048_576 or > MaxMeasured || totalWarmup <= 0 ||
            totalWarmup > totalMeasured || totalMeasured % 65_536 != 0 ||
            totalWarmup % concurrency != 0 || totalMeasured % concurrency != 0)
            throw new ArgumentException("invalid predeclared operation counts");
        var perWorker = totalMeasured / concurrency;
        var warm = totalWarmup / concurrency;
        var output = Path.GetFullPath(args[5]);
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        var warmups = new Window[3];
        var measurements = new Window[2];
        var controls = new Window[2];
        var injections = new Window[2];
        var latencyMeasurements = new Window[2];
        var latency = new LatencyHistogram.Summary[2];
        var heap = new HeapReceipt[4];
        var physicalSession = Guid.Empty;
        var meterCount = 0;

        try
        {
            ResidualTraceBoundary.Calibrate();
            await using (var fixture = await RpcAllocationBaselineFixture.CreateAsync(concurrency, pending, timed,
                sharedMemory: transport == "sharedmemory").ConfigureAwait(false))
            {
                physicalSession = fixture.PhysicalSession;
                await using var workers = new RpcAllocationBaselineWorkers(fixture.Rpc, concurrency);
                using var meter = new RpcAllocationMeterWitness(meterEnabled);
                meterCount = meter.InstrumentCount;
                // The initial warmup and forced heap snapshot are identical in both conditions.
                warmups[0] = Measure(fixture, workers, meter, warm, concurrency, true, false, pending, meterEnabled, false, traceIndex: 0);
                _ = Measure(fixture, workers, meter, ControlPerWorker, concurrency, false, false, pending, meterEnabled, false);
                _ = Measure(fixture, workers, meter, ControlPerWorker, concurrency, false, true, pending, meterEnabled, false);
                heap[0] = Heap(fixture);
                // Only this count differs. Do not insert a collection or replace a measured window.
                warmups[1] = Measure(fixture, workers, meter, postHeapWarmup / concurrency, concurrency,
                    true, false, pending, meterEnabled, false, traceIndex: 1);
                for (var i = 0; i < measurements.Length; i++)
                {
                    controls[i] = Measure(fixture, workers, meter, perWorker, concurrency, false, false,
                        pending, meterEnabled, false);
                    measurements[i] = Measure(fixture, workers, meter, perWorker, concurrency, true, false,
                        pending, meterEnabled, false, traceIndex: i + 2);
                    injections[i] = Measure(fixture, workers, meter, ControlPerWorker, concurrency, false, true,
                        pending, meterEnabled, false);
                }
                heap[1] = Heap(fixture);

                // Distinct timed windows: histogram writes never enter raw allocation windows.
                warmups[2] = Measure(fixture, workers, meter, warm, concurrency, true, false, pending, meterEnabled, true);
                for (var i = 0; i < latency.Length; i++)
                {
                    latencyMeasurements[i] = Measure(fixture, workers, meter, perWorker, concurrency, true, false,
                        pending, meterEnabled, true);
                    var counts = workers.CopyLatencyHistogram();
                    latency[i] = LatencyHistogram.Summarize(counts, totalMeasured);
                    // Every bucket, in order, as little-endian Int32 counts.
                    using var histogram = new BinaryWriter(File.Create(output + ".histogram-" + i + ".bin"));
                    foreach (var count in counts)
                        histogram.Write(count);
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
            writer.WriteNumber("warmupTotal", totalWarmup);
            writer.WriteNumber("postHeapWarmupTotal", postHeapWarmup);
            writer.WriteBoolean("traceRequested", ResidualTraceBoundary.Requested);
            WriteWindows(writer, "warmups", warmups);
            writer.WriteNumber("measuredTotal", totalMeasured);
            writer.WriteNumber("histogramBucketCount", LatencyHistogram.BucketCount);
            writer.WriteNumber("stopwatchFrequency", Stopwatch.Frequency);
            WriteWindows(writer, "measurements", measurements);
            WriteWindows(writer, "controls", controls);
            WriteWindows(writer, "injections", injections);
            WriteWindows(writer, "latencyMeasurements", latencyMeasurements);
            writer.WriteStartArray("latency");
            foreach (var item in latency)
            {
                writer.WriteStartObject();
                writer.WriteNumber("count", item.Count);
                WriteBounds(writer, "p50", item.P50);
                WriteBounds(writer, "p95", item.P95);
                WriteBounds(writer, "p99", item.P99);
                WriteBounds(writer, "p999", item.P999);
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
        bool pending, bool meterEnabled, bool recordLatency, int traceIndex = -2)
    {
        var requested = checked(perWorker * concurrency);
        var initial = fixture.WaitUntilDrained();
        if (!initial.IsDrained) throw new InvalidOperationException("initial physical drain");
        var handlers = fixture.CaptureHandlerCounts();
        var interceptorBefore = fixture.CaptureInterceptorCalls();
        var meterBefore = meter.Capture();
        using var process = Process.GetCurrentProcess();
        var runtimeBefore = RuntimeBoundary.Capture();
        if (traceIndex >= 0) ResidualTraceBoundary.Mark(traceIndex, 0, requested, 0);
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
        if (traceIndex >= 0) ResidualTraceBoundary.Mark(traceIndex, 1, requested, drained - before);
        var runtimeAfter = RuntimeBoundary.Capture();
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
            delta.Registered, delta.Published, delta.Consumed, runtimeBefore, runtimeAfter);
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
            WriteRuntime(writer, "runtimeBefore", w.RuntimeBefore);
            WriteRuntime(writer, "runtimeAfter", w.RuntimeAfter);
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
    }

    private readonly record struct Window(int Completed, long Bytes, long Logical, long Tail,
        double Seconds, long CpuTicks, int ClientPending, int HandlerCalls, int InterceptorCalls,
        int Registered, int Published, int Consumed, RuntimeBoundary RuntimeBefore, RuntimeBoundary RuntimeAfter);

    private readonly record struct RuntimeBoundary(int Threads, long PendingWork, long CompletedWork,
        int Gen0, int Gen1, int Gen2, long PauseTicks)
    {
        internal static RuntimeBoundary Capture() => new(ThreadPool.ThreadCount, ThreadPool.PendingWorkItemCount,
            ThreadPool.CompletedWorkItemCount, GC.CollectionCount(0), GC.CollectionCount(1),
            GC.CollectionCount(2), GC.GetTotalPauseDuration().Ticks);
    }

    private static void WriteRuntime(Utf8JsonWriter writer, string name, RuntimeBoundary value)
    {
        writer.WriteStartObject(name);
        writer.WriteNumber("threads", value.Threads);
        writer.WriteNumber("pendingWork", value.PendingWork);
        writer.WriteNumber("completedWork", value.CompletedWork);
        writer.WriteNumber("gen0", value.Gen0);
        writer.WriteNumber("gen1", value.Gen1);
        writer.WriteNumber("gen2", value.Gen2);
        writer.WriteNumber("pauseTicks", value.PauseTicks);
        writer.WriteEndObject();
    }
    private static void WriteBounds(Utf8JsonWriter writer, string name, LatencyHistogram.Bounds bounds)
    {
        writer.WriteNumber(name + "LowTicks", bounds.Low);
        writer.WriteNumber(name + "HighTicks", bounds.High);
    }

    private readonly record struct HeapReceipt(long LiveBytes, long HeapSize, long Fragmented, long WorkingSet);
}
