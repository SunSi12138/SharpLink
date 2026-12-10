using System;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using SharpLink.Abstractions;
using SharpLink.Client;
using SharpLink.Sdk;
using SharpLink.Server;

namespace SharpLink.Benchmarks;

[RpcContract]
public interface ISampledLeasedObserverBench : IService
{
    [NonCancellable]
    ValueTask<int> AddAsync(int left, int right);
}

internal sealed class SampledLeasedObserverStats
{
    internal int Created, Disposed, Pending, Success, Spans, Invalid, Ordinary, Pooled;
    internal void Select(bool pooled)
    {
        if (pooled) Interlocked.Increment(ref Pooled);
        else Interlocked.Increment(ref Ordinary);
    }
    internal (int Created, int Disposed, int Pending, int Success, int Spans, int Invalid, int Ordinary, int Pooled) Read()
        => (Volatile.Read(ref Created), Volatile.Read(ref Disposed), Volatile.Read(ref Pending),
            Volatile.Read(ref Success), Volatile.Read(ref Spans), Volatile.Read(ref Invalid),
            Volatile.Read(ref Ordinary), Volatile.Read(ref Pooled));
}

internal sealed class SampledLeasedObserverDependency : IDisposable
{
    internal SampledLeasedObserverStats Stats { get; }

    public SampledLeasedObserverDependency(SampledLeasedObserverStats stats)
    {
        Stats = stats;
        Interlocked.Increment(ref stats.Created);
    }

    public void Dispose() => Interlocked.Increment(ref Stats.Disposed);
}

internal sealed class SampledLeasedObserverService(SampledLeasedObserverDependency scope) : ISampledLeasedObserverBench
{
    public async ValueTask<int> AddAsync(int left, int right)
    {
        var before = Activity.Current;
        var wait = Task.Delay(1);
        if (!wait.IsCompleted)
            Interlocked.Increment(ref scope.Stats.Pending);
        await wait.ConfigureAwait(false);
        if (before is not { IsAllDataRequested: true } || !ReferenceEquals(before, Activity.Current))
            Interlocked.Increment(ref scope.Stats.Invalid);
        Interlocked.Increment(ref scope.Stats.Success);
        return left + right;
    }
}

internal static class SampledLeasedObserverBench
{
    private const int Workers = 24;
    private const int BinUs = 50;
    private const int BinCount = 4096;

    internal static Task RunAsync(string[] args) => args switch
    {
        ["server", var probe] => ServerAsync(probe == "probe"),
        ["client", var port, var warm, var duration] => ClientAsync(int.Parse(port), int.Parse(warm), int.Parse(duration)),
        _ => throw new ArgumentException("server probe|exact, or client port warm measure"),
    };

    private static async Task ServerAsync(bool probe)
    {
        var stats = new SampledLeasedObserverStats();
        // Materialize the source before its constructor can notify a registered listener.
        var serverSource = SharpLinkTelemetry.ServerActivitySource;
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => ReferenceEquals(source, serverSource),
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            SampleUsingParentId = static (ref ActivityCreationOptions<string> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                if (activity.Kind == ActivityKind.Server && activity.IsAllDataRequested)
                    Interlocked.Increment(ref stats.Spans);
            },
        };
        ActivitySource.AddActivityListener(listener);
        if (probe)
        {
            var field = typeof(SharpLinkServer).GetField("TemporaryLeasedObserverChoice",
                BindingFlags.Static | BindingFlags.NonPublic) ?? throw new InvalidOperationException("Missing temporary probe");
            field.SetValue(null, (Action<bool>)stats.Select);
        }
        await using var provider = new ServiceCollection().AddSingleton(stats)
            .AddScoped<SampledLeasedObserverDependency>().BuildServiceProvider(validateScopes: true);
        var builder = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .UseHeartbeat(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(20))
            .UseAdmissionControl(o =>
            {
                o.Global.UseConcurrency(128);
                o.MaxQueuedCalls = 0;
                o.MaxQueuedBytes = 0;
            });
        builder.UseServiceProvider(provider);
        builder.ReplaceService<ISampledLeasedObserverBench>(
            static sp => new SampledLeasedObserverService(sp.GetRequiredService<SampledLeasedObserverDependency>()),
            SharpLinkServiceLifetime.Call);
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = (SharpLinkServer)builder.Build();
        await server.StartAsync();
        var kernel = server.AdmissionStateKernelForTests ?? throw new InvalidOperationException("No admission control");
        using var process = Process.GetCurrentProcess();
        Console.WriteLine($"BENCH_PORT {port}");
        if (Console.ReadLine() != "start") throw new InvalidOperationException("missing start");
        var before = stats.Read();
        var alloc = GC.GetTotalAllocatedBytes(true);
        var cpu = process.TotalProcessorTime;
        Console.WriteLine("BENCH_STARTED");
        if (Console.ReadLine() != "stop") throw new InvalidOperationException("missing stop");
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        while (kernel.ActivePermits != 0 || kernel.QueuedCalls != 0)
            await Task.Delay(1, guard.Token);
        var afterCpu = process.TotalProcessorTime;
        var afterAlloc = GC.GetTotalAllocatedBytes(true);
        var end = stats.Read();
        Console.WriteLine("BENCH_RESULT " + JsonSerializer.Serialize(new
        {
            Created = end.Created - before.Created, Disposed = end.Disposed - before.Disposed,
            Pending = end.Pending - before.Pending, Success = end.Success - before.Success,
            Spans = end.Spans - before.Spans, Invalid = end.Invalid - before.Invalid,
            Ordinary = end.Ordinary - before.Ordinary, Pooled = end.Pooled - before.Pooled,
            Active = kernel.ActivePermits, Queued = kernel.QueuedCalls,
            CpuMs = (afterCpu - cpu).TotalMilliseconds, Allocated = afterAlloc - alloc,
        }));
        await server.StopAsync(TimeSpan.FromSeconds(3));
    }

    private static async Task ClientAsync(int port, int warm, int duration)
    {
        using var setup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var client = SharpClientBuilder.Create().UseTcp("127.0.0.1", port)
            .UseHeartbeat(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(20))
            .UseRequestTimeout(TimeSpan.FromSeconds(20)).Build();
        await client.ConnectAsync(setup.Token);
        var service = await BenchmarkEnvironment.PrepareServiceAsync<ISampledLeasedObserverBench>(client, setup.Token);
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
