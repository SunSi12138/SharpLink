using System;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SharpLink.Client;
using SharpLink.Server;

namespace SharpLink.Benchmarks;

internal static class RateOwnerPaired
{
    internal static async Task RunAsync(string[] args)
    {
        if (args[0] == "server")
            await ServerAsync(args[1] == "queued");
        else
            await ClientAsync(int.Parse(args[1]), int.Parse(args[2]), int.Parse(args[3]), int.Parse(args[4]));
    }

    private static async Task ServerAsync(bool queue)
    {
        long queued = 0, outstanding = 0;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, owner) =>
        {
            if (instrument.Name == "sharplink.admission.calls.queued")
                owner.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((instrument, delta, tags, state) =>
        {
            if (delta > 0)
                Interlocked.Add(ref queued, delta);
            Interlocked.Add(ref outstanding, delta);
        });
        listener.Start();
        var builder = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback);
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = builder.Build();
        server.EnableAdmissionControl(options =>
        {
            options.MaxQueuedCalls = 256;
            options.MaxQueuedBytes = 2 * 1024 * 1024;
            options.MaxQueueDelay = TimeSpan.FromSeconds(5);
            options.Global.UseTokenBucket(rate =>
            {
                rate.TokenLimit = queue ? 4 : 100_000_000;
                rate.TokensPerPeriod = queue ? 4 : 100_000_000;
                rate.ReplenishmentPeriod = queue ? TimeSpan.FromMilliseconds(2) : TimeSpan.FromHours(1);
            });
        });
        using var stop = new CancellationTokenSource();
        var serverTask = server.RunUntilStoppedAsync(stop.Token).AsTask();
        using var process = Process.GetCurrentProcess();
        Console.WriteLine($"BENCH_PORT {port}");
        if (Console.ReadLine() != "start")
            throw new InvalidOperationException("Expected start.");
        var alloc = GC.GetTotalAllocatedBytes(true);
        var cpu = process.TotalProcessorTime;
        var entered = Volatile.Read(ref queued);
        var initialOutstanding = Volatile.Read(ref outstanding);
        Console.WriteLine("BENCH_STARTED");
        if (Console.ReadLine() != "stop")
            throw new InvalidOperationException("Expected stop.");
        var endCpu = process.TotalProcessorTime;
        var endAlloc = GC.GetTotalAllocatedBytes(true);
        var lastOutstanding = Volatile.Read(ref outstanding);
        var n = Volatile.Read(ref queued) - entered;
        Console.WriteLine("BENCH_RESULT " + JsonSerializer.Serialize(
            new { CpuMs = (endCpu - cpu).TotalMilliseconds, Allocated = endAlloc - alloc,
                Queued = n, InitialOutstanding = initialOutstanding, FinalOutstanding = lastOutstanding }));
        await server.StopAsync(TimeSpan.FromSeconds(3));
        await stop.CancelAsync();
        try { await serverTask; }
        catch (OperationCanceledException) { }
    }

    private static async Task ClientAsync(int port, int workers, int warmSeconds, int measureSeconds)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        await using var client = SharpClientBuilder.Create()
            .UseTcp("127.0.0.1", port).DisableRequestTimeout().Build();
        await client.ConnectAsync(timeout.Token);
        var service = await BenchmarkEnvironment.PrepareServiceAsync<IBenchmarkRpc>(client, timeout.Token);
        var samples = Enumerable.Range(0, workers).Select(_ => new long[524_288]).ToArray();
        await RunAsync(warmSeconds, samples: null);
        Console.WriteLine("BENCH_READY");
        if (Console.ReadLine() != "start")
            throw new InvalidOperationException("Expected start.");
        using var process = Process.GetCurrentProcess();
        var alloc = GC.GetTotalAllocatedBytes(true);
        var cpu = process.TotalProcessorTime;
        var start = Stopwatch.GetTimestamp();
        var results = await RunAsync(measureSeconds, samples);
        var elapsed = Stopwatch.GetElapsedTime(start);
        var endCpu = process.TotalProcessorTime;
        var endAlloc = GC.GetTotalAllocatedBytes(true);
        Console.WriteLine("BENCH_MEASURE_COMPLETE");
        var count = results.Sum();
        var values = new long[count];
        var pos = 0;
        for (var i = 0; i < workers; ++i)
        {
            Array.Copy(samples[i], 0, values, pos, results[i]);
            pos += results[i];
        }
        Array.Sort(values);
        double Quantile(double q) => values[Math.Clamp((int)Math.Ceiling(q * count) - 1, 0, count - 1)]
                                      * 1_000_000d / Stopwatch.Frequency;
        Console.WriteLine("BENCH_RESULT " + JsonSerializer.Serialize(
            new { Count = count, WallMs = elapsed.TotalMilliseconds,
                CpuMs = (endCpu - cpu).TotalMilliseconds, Allocated = endAlloc - alloc,
                P50Us = Quantile(0.50), P90Us = Quantile(0.90), P99Us = Quantile(0.99) }));
        // Wait for the server to close its measurement window before disconnecting.
        _ = Console.ReadLine();
        await client.StopAsync();

        async Task<int[]> RunAsync(int seconds, long[][]? samples)
        {
            var until = Stopwatch.GetTimestamp() + (long)seconds * Stopwatch.Frequency;
            return await Task.WhenAll(Enumerable.Range(0, workers).Select(i =>
                Task.Run(async () =>
                {
                    var count = 0;
                    var latencies = samples?[i];
                    for (long ts; (ts = Stopwatch.GetTimestamp()) < until; ++count)
                    {
                        if (await service.AddAsync(11, 6) != 17)
                            throw new InvalidOperationException("Wrong Unary result.");
                        if (latencies is not null)
                        {
                            if (count == latencies.Length)
                                throw new InvalidOperationException("Latency buffer too small (no truncation).");
                            latencies[count] = Stopwatch.GetTimestamp() - ts;
                        }
                    }
                    return count;
                }, timeout.Token)));
        }
    }
}
