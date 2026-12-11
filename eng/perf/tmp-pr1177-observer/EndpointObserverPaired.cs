using System;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SharpLink.Abstractions;
using SharpLink.Client;
using SharpLink.Server;

namespace SharpLink.Benchmarks;

internal static class EndpointObserverPaired
{
    private const int HistogramLimitMicroseconds = 16_384;
    private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromMinutes(20);
    private static readonly TimeSpan HeartbeatTimeout = TimeSpan.FromMinutes(45);

    internal static async Task RunAsync(string[] args)
    {
        if (args[0] == "server")
            await ServerAsync();
        else
            await ClientAsync(int.Parse(args[1]), int.Parse(args[2]));
    }

    private static async Task ServerAsync()
    {
        var builder = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .UseHeartbeat(HeartbeatInterval, HeartbeatTimeout);
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = builder.Build();
        using var stop = new CancellationTokenSource();
        var serverTask = server.RunUntilStoppedAsync(stop.Token).AsTask();
        using var process = Process.GetCurrentProcess();
        Console.WriteLine($"BENCH_PORT {port}");
        while (Console.ReadLine() is { } command && command != "exit")
        {
            if (command != "mark") throw new InvalidOperationException("Unknown server command.");
            PrintMark(process);
        }
        await server.StopAsync(TimeSpan.FromSeconds(3));
        await stop.CancelAsync();
        try { await serverTask; }
        catch (OperationCanceledException) { }
    }

    private static void PrintMark(Process process)
    {
        process.Refresh();
        Console.WriteLine("BENCH_MARK " + JsonSerializer.Serialize(new
        {
            CpuMs = process.TotalProcessorTime.TotalMilliseconds,
            Allocated = GC.GetTotalAllocatedBytes(true),
        }));
    }

    private static async Task ClientAsync(int port, int workers)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(18));
        var policy = new CountingAdmissionPolicy();
        var histograms = Enumerable.Range(0, workers).Select(
            _ => new int[HistogramLimitMicroseconds + 1]).ToArray();
        await using var client = SharpClientBuilder.Create()
            .UseEndpoint(new SharpLinkEndpoint
            {
                Id = "local-persistent-c64-admission",
                Address = new SharpLinkTcpAddress(IPAddress.Loopback.ToString(), port)
            }, SharpLinkTransportFactories.Sockets())
            .UseHeartbeat(HeartbeatInterval, HeartbeatTimeout)
            .UseEndpointAdmission(policy).DisableRequestTimeout().Build();
        await client.ConnectAsync(timeout.Token);
        var service = await BenchmarkEnvironment.PrepareServiceAsync<IBenchmarkRpc>(client, timeout.Token);
        if (await service.AddAsync(11, 6) != 17)
            throw new InvalidOperationException("Wrong Unary setup result.");
        await WaitForReportsAsync();
        if (policy.Acquired != 1 || policy.Reported != 1 || policy.Errors != 0)
            throw new InvalidOperationException("Configured endpoint admission was not traversed.");
        using var process = Process.GetCurrentProcess();
        Console.WriteLine("BENCH_READY");
        while (Console.ReadLine() is { } command && command != "exit")
        {
            if (command == "mark")
            {
                PrintMark(process);
                continue;
            }
            var parts = command.Split(' ');
            if (parts is not ["run", var seconds, var sampling])
                throw new InvalidOperationException("Unknown client command.");
            var sample = sampling == "sample";
            if (sample)
                foreach (var row in histograms)
                    Array.Clear(row);
            int acquired = policy.Acquired, reported = policy.Reported;
            policy.ResetPeak();
            var alloc = GC.GetTotalAllocatedBytes(true);
            process.Refresh();
            var cpu = process.TotalProcessorTime;
            var start = Stopwatch.GetTimestamp();
            var results = await RunAsync(int.Parse(seconds), sample, start);
            await WaitForReportsAsync();
            var elapsed = Stopwatch.GetElapsedTime(start);
            process.Refresh();
            var endCpu = process.TotalProcessorTime;
            var endAlloc = GC.GetTotalAllocatedBytes(true);
            int totalSamples = 0;
            int p50 = 0, p90 = 0, p99 = 0, p999 = 0, overflow = 0;
            if (sample)
            {
                var merged = new int[HistogramLimitMicroseconds + 1];
                foreach (var row in histograms)
                {
                    for (var i = 0; i < row.Length; i++)
                        merged[i] += row[i];
                }
                totalSamples = merged.Sum();
                p50 = Percentile(merged, totalSamples, 0.5);
                p90 = Percentile(merged, totalSamples, 0.9);
                p99 = Percentile(merged, totalSamples, 0.99);
                p999 = Percentile(merged, totalSamples, 0.999);
                overflow = merged[HistogramLimitMicroseconds];
            }
            Console.WriteLine("BENCH_RESULT " + JsonSerializer.Serialize(new
            {
                Count = results.Sum(), WallMs = elapsed.TotalMilliseconds,
                CpuMs = (endCpu - cpu).TotalMilliseconds, Allocated = endAlloc - alloc,
                Acquired = policy.Acquired - acquired, Reported = policy.Reported - reported,
                PeakActive = policy.Peak, Errors = policy.Errors,
                Samples = totalSamples, P50Us = p50, P90Us = p90, P99Us = p99, P999Us = p999, Overflow = overflow
            }));
        }
        await client.StopAsync();

        async Task WaitForReportsAsync()
        {
            while (policy.Active != 0 || policy.Acquired != policy.Reported)
                await Task.Delay(1, timeout.Token);
        }

        async Task<int[]> RunAsync(int seconds, bool sample, long start)
        {
            var until = start + (long)seconds * Stopwatch.Frequency;
            return await Task.WhenAll(Enumerable.Range(0, workers).Select(worker =>
                Task.Run(async () =>
                {
                    var count = 0;
                    var histogram = histograms[worker];
                    while (true)
                    {
                        var sendAt = Stopwatch.GetTimestamp();
                        if (sendAt >= until) break;
                        if (await service.AddAsync(11, 6) != 17)
                            throw new InvalidOperationException("Wrong Unary result.");
                        // Stagger by worker. Warm windows use the same path with sampling off.
                        if (sample && (count & 31) == (worker & 31))
                        {
                            var usec = Stopwatch.GetElapsedTime(sendAt).TotalMicroseconds;
                            var bucket = Math.Min(HistogramLimitMicroseconds, (int)Math.Ceiling(usec));
                            histogram[bucket]++;
                        }
                        ++count;
                    }
                    return count;
                }, timeout.Token)));
        }
    }

    private static int Percentile(int[] histogram, int count, double fraction)
    {
        int accumulated = 0;
        int target = (int)Math.Ceiling(count * fraction);
        for (var i = 0; i < histogram.Length; i++)
        {
            accumulated += histogram[i];
            if (accumulated >= target)
                return i;
        }
        return 0;
    }

    private sealed class CountingAdmissionPolicy : ISharpLinkEndpointAdmissionPolicy
    {
        private int _active, _peak, _acquired, _reported, _errors;
        internal int Active => Volatile.Read(ref _active);
        internal int Peak => Volatile.Read(ref _peak);
        internal int Acquired => Volatile.Read(ref _acquired);
        internal int Reported => Volatile.Read(ref _reported);
        internal int Errors => Volatile.Read(ref _errors);
        internal void ResetPeak() => Volatile.Write(ref _peak, 0);

        public SharpLinkEndpointAdmissionDecision TryAcquire(
            in SharpLinkEndpointCandidate endpoint, in RpcMethodDescriptor method)
        {
            Interlocked.Increment(ref _acquired);
            var active = Interlocked.Increment(ref _active);
            int previous;
            while ((previous = Volatile.Read(ref _peak)) < active)
                if (Interlocked.CompareExchange(ref _peak, active, previous) == previous)
                    break;
            return new SharpLinkEndpointAdmissionDecision(true, 71, RetryAfter: null);
        }

        public void Report(in SharpLinkEndpointOutcome outcome, long reportToken)
        {
            if (reportToken != 71 || outcome.Kind != SharpLinkEndpointOutcomeKind.Success)
                Interlocked.Increment(ref _errors);
            Interlocked.Increment(ref _reported);
            Interlocked.Decrement(ref _active);
        }
    }
}
