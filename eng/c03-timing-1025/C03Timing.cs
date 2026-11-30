using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Diagnostics;
using System.Text.Json;

namespace SharpLink.Benchmarks;

// Runner-only overlay: both arms compile this exact source against their own real M01 fixture.
internal static class C03Timing
{
    private const int Bins = 131073; // 1µs buckets, last overflow. Reject a saturated P99.
    internal static async Task RunAsync(string[] args)
    {
        if (args.Length != 5 || args[0] is not ("sync" or "pending") ||
            !int.TryParse(args[1], out var c) || c is not (1 or 8) ||
            !int.TryParse(args[2], out var warm) || warm < 1 ||
            !int.TryParse(args[3], out var seconds) || seconds < 1)
            throw new ArgumentException("sync|pending 1|8 warmSeconds sampleSeconds output.json");
        var pending = args[0] == "pending";
        await using var fixture = await RpcAllocationBaselineFixture.CreateAsync(c, pending, timed: pending);
        using var process = Process.GetCurrentProcess();
        var hist = Enumerable.Range(0, c).Select(_ => new int[Bins]).ToArray();
        var perWorker = new int[c];
        async Task RunWorkers(long stop)
        {
            async Task Worker(int id)
            {
                var buckets = hist[id];
                var count = 0;
                do
                {
                    var start = Stopwatch.GetTimestamp();
                    var v = await fixture.Rpc.AddAsync(id, count).ConfigureAwait(false);
                    var end = Stopwatch.GetTimestamp();
                    if (v != id + count) throw new InvalidOperationException("Incorrect RPC response.");
                    var us = (long)Math.Ceiling((double)(end - start) * 1_000_000 / Stopwatch.Frequency);
                    buckets[(int)Math.Min(Bins - 1, us)]++;
                    count++;
                } while (Stopwatch.GetTimestamp() < stop);
                perWorker[id] = count;
            }
            var workers = new Task[c];
            for (var i = 0; i < c; i++) workers[i] = Worker(i);
            await Task.WhenAll(workers).ConfigureAwait(false);
        }
        await RunWorkers(Stopwatch.GetTimestamp() + warm * Stopwatch.Frequency);
        if (!fixture.WaitUntilDrained().IsDrained) throw new InvalidOperationException("Warmup did not drain.");
        foreach (var h in hist) Array.Clear(h);
        Array.Clear(perWorker);
        var before = fixture.CaptureHandlerCounts();
        process.Refresh();
        var cpu0 = process.TotalProcessorTime;
        var t0 = Stopwatch.GetTimestamp();
        await RunWorkers(t0 + seconds * Stopwatch.Frequency);
        var wall = Stopwatch.GetElapsedTime(t0).TotalSeconds;
        process.Refresh();
        var cpu = (process.TotalProcessorTime - cpu0).TotalSeconds;
        var drain = fixture.WaitUntilDrained();
        var counts = fixture.CaptureHandlerCounts().Since(before);
        var n = perWorker.Sum();
        var genuine = pending ? n : 0;
        if (perWorker.Any(x => x == 0) || !drain.IsDrained || counts != new HandlerCounts(n,genuine,genuine,genuine))
            throw new InvalidOperationException($"Invalid ownership or correctness: {n}, {counts}, {drain}.");
        long rank = (99L*n+99)/100, seen = 0;
        var p99 = 0; long histogramCount = 0;
        for (var bin=0;bin<Bins;bin++)
        {
            long freq = 0;
            foreach (var h in hist) freq += h[bin];
            histogramCount += freq;
            if (seen < rank && (seen += freq) >= rank) p99 = bin;
        }
        if (histogramCount != n || p99 <= 0 || p99 >= Bins-1 || cpu <= 0)
            throw new InvalidOperationException("Invalid histogram or CPU observation.");
        var result = new { profile=args[0], concurrency=c, warmSeconds=warm, sampleSeconds=seconds, wall, n, perWorker,
            qps=n/wall, p99Us=p99, cpuSeconds=cpu, cpuUsPerRpc=1e6*cpu/n, processCores=cpu/wall,
            counts, drain, histogramCount, session=fixture.PhysicalSession, runtime=Environment.Version.ToString(),
            processors=Environment.ProcessorCount, receipt="PASS" };
        await File.WriteAllTextAsync(args[4], JsonSerializer.Serialize(result, new JsonSerializerOptions {WriteIndented=true}));
    }
}
