using System;
using System.Diagnostics;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Tasks;

namespace SharpLink.Benchmarks;

// Experiment-local overlay only; never a qualification run.
internal static class R01DiagnosticsRunner
{
    internal static async Task RunAsync(string[] args)
    {
        if (args.Length != 5 || args[0] is not ("pending-timed" or "sync-timed") ||
            args[2] is not ("off" or "on"))
            throw new ArgumentException("profile concurrency meter operations-per-worker output");
        var profile = args[0];
        var concurrency = int.Parse(args[1], System.Globalization.CultureInfo.InvariantCulture);
        var meterOn = args[2] == "on";
        var operations = int.Parse(args[3], System.Globalization.CultureInfo.InvariantCulture);
        var output = Path.GetFullPath(args[4]);
        var kind = Environment.GetEnvironmentVariable("R01_DIAGNOSTIC_KIND");
        var dump = Environment.GetEnvironmentVariable("R01_HEAP_DUMP") == "1";
        if (kind is not ("tail" or "heap" or "jit") || concurrency is not (1 or 8) ||
            operations is < 128 or > 131072 || operations % 16 != 0 ||
            !RuntimeFeature.IsDynamicCodeCompiled || Environment.Version.Major != 10)
            throw new InvalidOperationException("invalid R01 diagnostic configuration");

        Directory.CreateDirectory(output);
        await using var fixture = await RpcAllocationBaselineFixture.CreateAsync(
            concurrency, profile == "pending-timed", timed: true).ConfigureAwait(false);
        await using var workers = new RpcAllocationBaselineWorkers(fixture.Rpc, concurrency);
        using var meter = new RpcAllocationMeterWitness(meterOn);
        Write("configuration", new
        {
            kind, profile, concurrency, meter = args[2], operations,
            warmupPerWorker = Math.Min(32768, operations), stopwatchFrequency = Stopwatch.Frequency,
            sampleEvery = 16, runtime = Environment.Version.ToString(), serverGc = GCSettings.IsServerGC,
            physicalSession = fixture.PhysicalSession, processId = Environment.ProcessId,
            status = "DIAGNOSTIC_ONLY_NOT_QUALIFICATION"
        });

        if (kind == "heap") Snapshot("startup", requestDump: dump);
        Window("warmup", Math.Min(32768, operations));
        if (kind == "heap") Snapshot("after-warmup");
        for (var i = 0; i < 2; i++)
        {
            Window($"measured-{i}", operations);
            if (kind == "heap") Snapshot($"after-window-{i}");
        }
        if (kind == "heap")
        {
            // Keep both peers and workers alive. Do not clear pools or evict caches.
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true);
            Snapshot("post-full-gc", requestDump: dump);
            await Task.Delay(250).ConfigureAwait(false);
            Snapshot("idle-250ms");
        }
        GC.KeepAlive(workers);
        GC.KeepAlive(fixture);
        Write("receipt", new { status = "DIAGNOSTIC_VALID_NOT_QUALIFICATION", completedWindows = 2 });

        void Write(string name, object value)
        {
            File.WriteAllText(Path.Combine(output, name + ".json"),
                JsonSerializer.Serialize(value, new JsonSerializerOptions
                {
                    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                    WriteIndented = true
                }));
        }

        void RequireDrained()
        {
            if (!fixture.WaitUntilDrained().IsDrained)
                throw new InvalidOperationException("physical session or drain witness failed");
        }

        void Window(string name, int perWorker)
        {
            RequireDrained();
            var initial = fixture.CaptureDrainState();
            var handlersBefore = fixture.CaptureHandlerCounts();
            var meterBefore = meter.Capture();
            using var process = Process.GetCurrentProcess();
            var cpuBefore = process.TotalProcessorTime.Ticks;
            var started = Stopwatch.GetTimestamp();
            var result = workers.RunWindow(perWorker, invokeRpc: true);
            RequireDrained();
            var elapsed = Stopwatch.GetElapsedTime(started).TotalSeconds;
            process.Refresh();
            var cpu = process.TotalProcessorTime.Ticks - cpuBefore;
            var final = fixture.CaptureDrainState();
            var handlers = fixture.CaptureHandlerCounts().Since(handlersBefore);
            var witness = meter.Capture().Since(meterBefore);
            var requested = checked(perWorker * concurrency);
            var pending = profile == "pending-timed" ? requested : 0;
            var samples = workers.CaptureLatencySamples();
            var valid = initial.IsDrained && final.IsDrained && result.Error is null &&
                result.Completed == requested && handlers.Calls == requested &&
                handlers.Registered == pending && handlers.Published == pending &&
                handlers.Consumed == pending && meter.IsValidMode() &&
                witness.Matches(meterOn ? requested : 0) && elapsed > 0 && cpu > 0;
            foreach (var worker in samples)
                if (worker.Length != (kind == "tail" ? perWorker / 16 : 0))
                    valid = false;
            Write(name, new
            {
                valid, requested, completed = result.Completed, result.ClientPendingObserved,
                handlers, meterReceipt = witness, initial, final, elapsedSeconds = elapsed,
                processCpuTicks = cpu, sampleTicksByWorker = samples, error = result.Error?.ToString()
            });
            if (!valid)
                throw new InvalidOperationException($"invalid R01 diagnostic window {name}");
        }

        void Snapshot(string name, bool requestDump = false)
        {
            RequireDrained();
            using var process = Process.GetCurrentProcess();
            var gc = GC.GetGCMemoryInfo();
            Write(name, new
            {
                managedLiveBytesEstimate = GC.GetTotalMemory(forceFullCollection: false),
                lastGcHeapSizeBytes = gc.HeapSizeBytes, lastGcCommittedBytes = gc.TotalCommittedBytes,
                lastGcFragmentedBytes = gc.FragmentedBytes, lastGcIndex = gc.Index,
                totalAllocatedBytes = GC.GetTotalAllocatedBytes(precise: true),
                gen0Collections = GC.CollectionCount(0), gen1Collections = GC.CollectionCount(1),
                gen2Collections = GC.CollectionCount(2), totalGcPauseTicks = GC.GetTotalPauseDuration().Ticks,
                rssBytes = process.WorkingSet64, privateBytes = process.PrivateMemorySize64,
                threadPoolThreads = ThreadPool.ThreadCount, processThreads = process.Threads.Count,
                drain = fixture.CaptureDrainState()
            });
            if (!requestDump)
                return;
            var request = Path.Combine(output, name + ".dump-request");
            var ack = Path.Combine(output, name + ".dump-ack");
            File.WriteAllText(request + ".tmp", Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
            File.Move(request + ".tmp", request);
            var deadline = Stopwatch.StartNew();
            while (!File.Exists(ack) && deadline.Elapsed < TimeSpan.FromMinutes(5))
                Thread.Sleep(20);
            if (!File.Exists(ack) || File.ReadAllText(ack) != "OK")
                throw new InvalidOperationException($"external heap capture failed at {name}");
        }
    }
}
