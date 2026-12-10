using System;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SharpLink.Client;
using SharpLink.Server;

namespace SharpLink.Benchmarks;

internal static class StaticSlotPlanPaired
{
    internal static async Task RunAsync(string[] args)
    {
        if (args[0] == "server")
            await RunServerAsync(int.Parse(args[1]));
        else
            await RunClientAsync(int.Parse(args[1]), int.Parse(args[2]), int.Parse(args[3]), int.Parse(args[4]));
    }

    private static async Task RunServerAsync(int slots)
    {
        var builder = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback);
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = builder.Build();
        server.EnableAdmissionControl(options =>
        {
            options.Global.UseConcurrency(128);
            options.AddContract<IBenchmarkRpc>(static rule => rule.UseConcurrency(96));
            if (slots == 3)
                options.AddMethod<IBenchmarkRpc>(nameof(IBenchmarkRpc.AddAsync), static rule => rule.UseConcurrency(64));
        });
        var kernel = ((SharpLinkServer)server).AdmissionStateKernelForTests
            ?? throw new InvalidOperationException("The server must have an admission lifecycle kernel.");
        if (kernel.RuleStateCount != slots || slots is not (2 or 3))
            throw new InvalidOperationException($"Installed {kernel.RuleStateCount} static scope rules, expected {slots}.");
        using var stop = new CancellationTokenSource();
        var task = server.RunUntilStoppedAsync(stop.Token).AsTask();
        using var process = Process.GetCurrentProcess();
        Console.WriteLine($"BENCH_PORT {port}");
        if (Console.ReadLine() != "start") throw new InvalidOperationException("Expected start.");
        var alloc = GC.GetTotalAllocatedBytes(true);
        var cpu = process.TotalProcessorTime;
        Console.WriteLine("BENCH_STARTED");
        if (Console.ReadLine() != "stop") throw new InvalidOperationException("Expected stop.");
        using var drain = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        while (kernel.ActivePermits != 0 || kernel.QueuedCalls != 0)
            await Task.Delay(1, drain.Token);
        var endCpu = process.TotalProcessorTime;
        var endAlloc = GC.GetTotalAllocatedBytes(true);
        Console.WriteLine("BENCH_RESULT " + JsonSerializer.Serialize(
            new { CpuMs = (endCpu - cpu).TotalMilliseconds, Allocated = endAlloc - alloc,
                Scopes = kernel.RuleStateCount, Active = kernel.ActivePermits, Queued = kernel.QueuedCalls }));
        await server.StopAsync(TimeSpan.FromSeconds(3));
        await stop.CancelAsync();
        try { await task; }
        catch (OperationCanceledException) { }
    }

    private static async Task RunClientAsync(int port, int workers, int warmSeconds, int measureSeconds)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        await using var client = SharpClientBuilder.Create()
            .UseTcp("127.0.0.1", port).DisableRequestTimeout().Build();
        await client.ConnectAsync(timeout.Token);
        var service = await BenchmarkEnvironment.PrepareServiceAsync<IBenchmarkRpc>(client, timeout.Token);
        if (await service.AddAsync(11, 6) != 17)
            throw new InvalidOperationException("Wrong setup result.");
        await MeasureAsync(warmSeconds);
        Console.WriteLine("BENCH_READY");
        if (Console.ReadLine() != "start") throw new InvalidOperationException("Expected start.");
        using var process = Process.GetCurrentProcess();
        var alloc = GC.GetTotalAllocatedBytes(true);
        var cpu = process.TotalProcessorTime;
        var start = Stopwatch.GetTimestamp();
        var results = await MeasureAsync(measureSeconds);
        var elapsed = Stopwatch.GetElapsedTime(start);
        var endCpu = process.TotalProcessorTime;
        var endAlloc = GC.GetTotalAllocatedBytes(true);
        Console.WriteLine("BENCH_RESULT " + JsonSerializer.Serialize(new
        {
            Count = results.Sum(), WallMs = elapsed.TotalMilliseconds,
            CpuMs = (endCpu - cpu).TotalMilliseconds, Allocated = endAlloc - alloc,
        }));
        _ = Console.ReadLine();
        await client.StopAsync();

        async Task<int[]> MeasureAsync(int seconds)
        {
            var until = Stopwatch.GetTimestamp() + (long)seconds * Stopwatch.Frequency;
            return await Task.WhenAll(Enumerable.Range(0, workers).Select(i =>
                Task.Run(async () =>
                {
                    var count = 0;
                    for (; Stopwatch.GetTimestamp() < until; ++count)
                        if (await service.AddAsync(11, 6) != 17)
                            throw new InvalidOperationException("Wrong Unary result.");
                    return count;
                }, timeout.Token)));
        }
    }
}
