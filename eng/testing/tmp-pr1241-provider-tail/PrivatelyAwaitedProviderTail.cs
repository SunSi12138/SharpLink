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
public interface IPrivatelyAwaitedProviderTail : IService
{
    ValueTask<int> AddAsync(int left, int right, CancellationToken cancellationToken);
}

internal sealed class ProviderTailStats
{
    internal int Entered, Created, Began, Pending, Ended, Handled;
}

internal sealed class ProviderTailDependency : IAsyncDisposable
{
    internal ProviderTailStats Stats { get; }
    public ProviderTailDependency(ProviderTailStats stats)
    {
        Stats = stats;
        Interlocked.Increment(ref stats.Created);
    }

    public async ValueTask DisposeAsync()
    {
        Interlocked.Increment(ref Stats.Began);
        var delay = Task.Delay(1);
        if (!delay.IsCompleted) Interlocked.Increment(ref Stats.Pending);
        await delay.ConfigureAwait(false);
        Interlocked.Increment(ref Stats.Ended);
    }
}

internal sealed class ProviderTailService(ProviderTailDependency dependency) : IPrivatelyAwaitedProviderTail
{
    public ValueTask<int> AddAsync(int left, int right, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Interlocked.Increment(ref dependency.Stats.Handled);
        return ValueTask.FromResult(left + right);
    }
}

internal sealed class ProviderTailLegacyPass(ProviderTailStats stats) : ISharpLinkServerInterceptor
{
    public ValueTask InvokeAsync(SharpLinkServerInvocationContext context, SharpLinkServerInvocationDelegate next)
    {
        Interlocked.Increment(ref stats.Entered);
        return next(context);
    }
}

internal static class PrivatelyAwaitedProviderTail
{
    private const int Workers = 4;
    private const int BinUs = 5;
    private const int BinCount = 16384;
    internal static Task RunAsync(string[] args) => args switch
    {
        ["server"] => ServerAsync(),
        ["client", var port, var calls] => ClientAsync(int.Parse(port), int.Parse(calls)),
        _ => throw new InvalidOperationException("invalid provider tail peer"),
    };

    private static async Task ServerAsync()
    {
        var stats = new ProviderTailStats();
        await using var provider = new ServiceCollection().AddSingleton(stats)
            .AddScoped<ProviderTailDependency>().BuildServiceProvider(validateScopes: true);
        var builder = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .UseHeartbeat(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(20))
            .UseServiceProvider(provider)
            .AddInterceptor(new ProviderTailLegacyPass(stats))
            .ReplaceService<IPrivatelyAwaitedProviderTail>(
                sp => new ProviderTailService(sp.GetRequiredService<ProviderTailDependency>()),
                SharpLinkServiceLifetime.Call);
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = (SharpLinkServer)builder.Build();
        await server.StartAsync();
        using var process = Process.GetCurrentProcess();
        var hitField = typeof(SharpLinkServer).Assembly.GetType("SharpLink.Server.ServiceLease")?
            .GetField("Temporary1241ProviderHits", BindingFlags.NonPublic | BindingFlags.Static);
        int Hits() => (int?)hitField?.GetValue(null) ?? 0;
        (int Entered, int Created, int Began, int Pending, int Ended, int Handled) Counters() =>
            (Volatile.Read(ref stats.Entered), Volatile.Read(ref stats.Created), Volatile.Read(ref stats.Began),
             Volatile.Read(ref stats.Pending), Volatile.Read(ref stats.Ended), Volatile.Read(ref stats.Handled));
        Console.WriteLine($"TAIL_PORT {port}");
        if (Console.ReadLine() != "start") throw new InvalidOperationException("missing start");
        var before = Counters();
        var hits = Hits();
        var alloc = GC.GetTotalAllocatedBytes(true);
        var cpu = process.TotalProcessorTime;
        Console.WriteLine("TAIL_START");
        if (Console.ReadLine() != "stop") throw new InvalidOperationException("missing stop");
        var endCpu = process.TotalProcessorTime;
        var endAlloc = GC.GetTotalAllocatedBytes(true);
        var after = Counters();
        Console.WriteLine("TAIL_RESULT " + JsonSerializer.Serialize(new
        {
            Entered = after.Entered - before.Entered, Created = after.Created - before.Created,
            Began = after.Began - before.Began, Pending = after.Pending - before.Pending,
            Ended = after.Ended - before.Ended, Handled = after.Handled - before.Handled,
            Hits = Hits() - hits, Allocated = endAlloc - alloc,
            CpuMs = (endCpu - cpu).TotalMilliseconds,
        }));
        await server.StopAsync(TimeSpan.FromSeconds(3));
    }

    private static async Task ClientAsync(int port, int calls)
    {
        using var setup = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var client = SharpClientBuilder.Create().UseTcp("127.0.0.1", port)
            .UseHeartbeat(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(20))
            .DisableRequestTimeout().Build();
        await client.ConnectAsync(setup.Token);
        var service = await BenchmarkEnvironment.PrepareServiceAsync<IPrivatelyAwaitedProviderTail>(client, setup.Token);
        var histograms = Enumerable.Range(0, Workers).Select(static _ => new int[BinCount]).ToArray();
        await Calls(calls <= 4096 ? 2048 : 32768, measure: false);
        Console.WriteLine("TAIL_READY");
        if (Console.ReadLine() != "start") throw new InvalidOperationException("missing start");
        using var process = Process.GetCurrentProcess();
        var alloc = GC.GetTotalAllocatedBytes(true);
        var cpu = process.TotalProcessorTime;
        var wall = Stopwatch.GetTimestamp();
        await Calls(calls, measure: true);
        var elapsed = Stopwatch.GetElapsedTime(wall);
        var endCpu = process.TotalProcessorTime;
        var endAlloc = GC.GetTotalAllocatedBytes(true);
        var full = new int[BinCount];
        foreach (var h in histograms)
            for (var k = 0; k < BinCount; k++) full[k] += h[k];
        if (full.Sum() != WorkerTotal(calls)) throw new InvalidOperationException("latency counts differ");
        int Quantile(double p)
        {
            var rank = Math.Ceiling(p * WorkerTotal(calls));
            var seen = 0;
            for (var k = 0; k < BinCount; k++)
            {
                seen += full[k];
                if (seen >= rank) return (k + 1) * BinUs;
            }
            throw new InvalidOperationException("missing latency rank");
        }

        Console.WriteLine("TAIL_RESULT " + JsonSerializer.Serialize(new
        {
            Count = WorkerTotal(calls), WallMs = elapsed.TotalMilliseconds,
            Allocated = endAlloc - alloc, CpuMs = (endCpu - cpu).TotalMilliseconds,
            P50 = Quantile(.5), P90 = Quantile(.9), P99 = Quantile(.99), P999 = Quantile(.999),
        }));
        _ = Console.ReadLine();
        await client.StopAsync();

        int WorkerTotal(int n) => (n / Workers) * Workers;
        Task Calls(int n, bool measure) => Task.WhenAll(Enumerable.Range(0, Workers).Select(work => Task.Run(async () =>
        {
            for (var x = 0; x < n / Workers; x++)
            {
                var start = measure ? Stopwatch.GetTimestamp() : 0;
                if (await service.AddAsync(work, x, CancellationToken.None).ConfigureAwait(false) != work + x)
                    throw new InvalidOperationException("wrong generated response");
                if (measure)
                    histograms[work][(int)Math.Min(BinCount - 1, Stopwatch.GetElapsedTime(start).TotalMicroseconds / BinUs)]++;
            }
        })));
    }
}
