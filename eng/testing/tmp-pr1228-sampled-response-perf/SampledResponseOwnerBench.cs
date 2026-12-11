using System;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SharpLink.Abstractions;
using SharpLink.Client;
using SharpLink.Sdk;
using SharpLink.Server;

namespace SharpLink.Benchmarks;

[RpcContract]
public interface ISampledResponseOwnerBench : IService
{
    [NonCancellable]
    ValueTask<int> AddAsync(int left, int right);
}

internal sealed class SampledResponseOwnerService : ISampledResponseOwnerBench
{
    internal int Completed, Pending;
    public async ValueTask<int> AddAsync(int left, int right)
    {
        var wait = Task.Delay(1);
        if (!wait.IsCompleted) Interlocked.Increment(ref Pending);
        await wait.ConfigureAwait(false);
        Interlocked.Increment(ref Completed);
        return left + right;
    }
}

internal static class SampledResponseOwnerBench
{
    private const int Workers = 24;
    private const int BinUs = 5;
    private const int BinCount = 16384;

    internal static Task RunAsync(string[] args) => args switch
    {
        ["server", _] => ServerAsync(),
        ["client", var port, var warm, var duration] => ClientAsync(int.Parse(port), int.Parse(warm), int.Parse(duration)),
        _ => throw new ArgumentException("server probe|exact, or client port warm measure"),
    };

    private static async Task ServerAsync()
    {
        var service = new SampledResponseOwnerService();
        var source = SharpLinkTelemetry.ServerActivitySource;
        if (source.HasListeners()) throw new InvalidOperationException("unexpected existing server Activity listener");
        var spans = 0;
        var invalid = 0;
        using var listener = new ActivityListener
        {
            ShouldListenTo = activitySource => ReferenceEquals(activitySource, source),
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            SampleUsingParentId = static (ref ActivityCreationOptions<string> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                if (!activity.IsAllDataRequested || !ReferenceEquals(activity, Activity.Current))
                    Interlocked.Increment(ref invalid);
                Interlocked.Increment(ref spans);
            },
        };
        ActivitySource.AddActivityListener(listener);
        var builder = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .UseHeartbeat(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(20))
            .ReplaceService<ISampledResponseOwnerBench>(service);
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = (SharpLinkServer)builder.Build();
        await server.StartAsync();
        using var process = Process.GetCurrentProcess();
        Console.WriteLine($"BENCH_PORT {port}");
        if (Console.ReadLine() != "start") throw new InvalidOperationException("missing start");
        var before = Volatile.Read(ref service.Completed);
        var pendingBefore = Volatile.Read(ref service.Pending);
        var spansBefore = Volatile.Read(ref spans);
        var invalidBefore = Volatile.Read(ref invalid);
        var alloc = GC.GetTotalAllocatedBytes(true);
        var cpu = process.TotalProcessorTime;
        Console.WriteLine("BENCH_STARTED");
        if (Console.ReadLine() != "stop") throw new InvalidOperationException("missing stop");
        var afterCpu = process.TotalProcessorTime;
        var afterAlloc = GC.GetTotalAllocatedBytes(true);
        Console.WriteLine("BENCH_RESULT " + JsonSerializer.Serialize(new
        {
            Success = Volatile.Read(ref service.Completed) - before,
            Pending = Volatile.Read(ref service.Pending) - pendingBefore,
            Spans = Volatile.Read(ref spans) - spansBefore,
            Invalid = Volatile.Read(ref invalid) - invalidBefore,
            CpuMs = (afterCpu - cpu).TotalMilliseconds, Allocated = afterAlloc - alloc,
        }));
        await server.StopAsync(TimeSpan.FromSeconds(3));
    }

    private static async Task ClientAsync(int port, int warm, int duration)
    {
        using var setup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var client = SharpClientBuilder.Create().UseTcp("127.0.0.1", port)
            .UseHeartbeat(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(20))
            .UseRequestTimeout(TimeSpan.FromSeconds(30)).Build();
        await client.ConnectAsync(setup.Token);
        var service = await BenchmarkEnvironment.PrepareServiceAsync<ISampledResponseOwnerBench>(client, setup.Token);
        var hist = Enumerable.Range(0, Workers).Select(static _ => new int[BinCount]).ToArray();
        await MeasureAsync(warm, captureLatency: false);
        Console.WriteLine("BENCH_READY");
        if (Console.ReadLine() != "start") throw new InvalidOperationException("missing start");
        using var process = Process.GetCurrentProcess();
        var alloc = GC.GetTotalAllocatedBytes(true);
        var cpu = process.TotalProcessorTime;
        var start = Stopwatch.GetTimestamp();
        var done = (await MeasureAsync(duration, captureLatency: true)).Sum();
        var elapsed = Stopwatch.GetElapsedTime(start);
        var endCpu = process.TotalProcessorTime;
        var endAlloc = GC.GetTotalAllocatedBytes(true);
        var all = new int[BinCount];
        foreach (var m in hist)
            for (var i = 0; i < BinCount; i++)
                all[i] += m[i];
        if (all.Sum() != done) throw new InvalidOperationException("latency witness count mismatch");
        double Percentile(double quantile)
        {
            var toFind = Math.Ceiling(quantile * done);
            var sum = 0;
            for (var i = 0; i < all.Length; i++)
            {
                sum += all[i];
                if (sum >= toFind) return ((i+1) * BinUs) / 1000.0;
            }
            throw new InvalidOperationException("invalid percentile");
        }
        Console.WriteLine("BENCH_RESULT " + JsonSerializer.Serialize(new
        {
            Count = done, WallMs = elapsed.TotalMilliseconds, CpuMs = (endCpu - cpu).TotalMilliseconds,
            Allocated = endAlloc - alloc, P50 = Percentile(.5), P90 = Percentile(.9),
            P99 = Percentile(.99), P999 = Percentile(.999), Overflow = all[^1],
        }));
        _ = Console.ReadLine();
        await client.StopAsync();

        Task<int[]> MeasureAsync(int seconds, bool captureLatency)
        {
            var until = Stopwatch.GetTimestamp() + (long)seconds * Stopwatch.Frequency;
            return Task.WhenAll(Enumerable.Range(0, Workers).Select(slot => Task.Run(async () =>
            {
                var n = 0;
                while (Stopwatch.GetTimestamp() < until)
                {
                    var stamp = captureLatency ? Stopwatch.GetTimestamp() : 0;
                    if (await service.AddAsync(slot, 13).ConfigureAwait(false) != slot + 13)
                        throw new InvalidOperationException("wrong Unary response");
                    if (captureLatency)
                        hist[slot][(int)Math.Min(BinCount-1,
                            Stopwatch.GetElapsedTime(stamp).TotalMicroseconds / BinUs)]++;
                    ++n;
                }
                return n;
            })));
        }
    }
}
