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
    internal static async Task RunAsync(string[] args)
    {
        if (args[0] == "server")
            await ServerAsync();
        else
            await ClientAsync(int.Parse(args[1]), int.Parse(args[2]), int.Parse(args[3]), int.Parse(args[4]));
    }

    private static async Task ServerAsync()
    {
        var builder = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback);
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = builder.Build();
        using var stop = new CancellationTokenSource();
        var serverTask = server.RunUntilStoppedAsync(stop.Token).AsTask();
        using var process = Process.GetCurrentProcess();
        Console.WriteLine($"BENCH_PORT {port}");
        if (Console.ReadLine() != "start") throw new InvalidOperationException("Expected start.");
        var alloc = GC.GetTotalAllocatedBytes(true);
        var cpu = process.TotalProcessorTime;
        Console.WriteLine("BENCH_STARTED");
        if (Console.ReadLine() != "stop") throw new InvalidOperationException("Expected stop.");
        var endCpu = process.TotalProcessorTime;
        var endAlloc = GC.GetTotalAllocatedBytes(true);
        Console.WriteLine("BENCH_RESULT " + JsonSerializer.Serialize(
            new { CpuMs = (endCpu - cpu).TotalMilliseconds, Allocated = endAlloc - alloc }));
        await server.StopAsync(TimeSpan.FromSeconds(3));
        await stop.CancelAsync();
        try { await serverTask; }
        catch (OperationCanceledException) { }
    }

    private static async Task ClientAsync(int port, int workers, int warmSeconds, int measureSeconds)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var policy = new CountingAdmissionPolicy();
        await using var client = SharpClientBuilder.Create()
            .UseEndpoint(new SharpLinkEndpoint
            {
                Id = "local-configured-admission",
                Address = new SharpLinkTcpAddress(IPAddress.Loopback.ToString(), port)
            }, SharpLinkTransportFactories.Sockets())
            .UseEndpointAdmission(policy).DisableRequestTimeout().Build();
        await client.ConnectAsync(timeout.Token);
        var service = await BenchmarkEnvironment.PrepareServiceAsync<IBenchmarkRpc>(client, timeout.Token);
        if (await service.AddAsync(11, 6) != 17)
            throw new InvalidOperationException("Wrong Unary setup result.");
        await WaitForReportsAsync();
        if (policy.Acquired != 1 || policy.Reported != 1 || policy.Errors != 0)
            throw new InvalidOperationException("Configured endpoint admission was not actually traversed.");
        await RunAsync(warmSeconds);
        await WaitForReportsAsync();
        Console.WriteLine("BENCH_READY");
        if (Console.ReadLine() != "start") throw new InvalidOperationException("Expected start.");
        using var process = Process.GetCurrentProcess();
        int acquired = policy.Acquired, reported = policy.Reported;
        policy.ResetPeak();
        var alloc = GC.GetTotalAllocatedBytes(true);
        var cpu = process.TotalProcessorTime;
        var start = Stopwatch.GetTimestamp();
        var results = await RunAsync(measureSeconds);
        await WaitForReportsAsync();
        var elapsed = Stopwatch.GetElapsedTime(start);
        var endCpu = process.TotalProcessorTime;
        var endAlloc = GC.GetTotalAllocatedBytes(true);
        Console.WriteLine("BENCH_RESULT " + JsonSerializer.Serialize(
            new { Count = results.Sum(), WallMs = elapsed.TotalMilliseconds,
                CpuMs = (endCpu - cpu).TotalMilliseconds, Allocated = endAlloc - alloc,
                Acquired = policy.Acquired - acquired, Reported = policy.Reported - reported,
                PeakActive = policy.Peak, Errors = policy.Errors }));
        // Do not close the session until the server has ended its measurement window.
        _ = Console.ReadLine();
        await client.StopAsync();

        async Task WaitForReportsAsync()
        {
            while (policy.Active != 0 || policy.Acquired != policy.Reported)
                await Task.Delay(1, timeout.Token);
        }

        async Task<int[]> RunAsync(int seconds)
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
