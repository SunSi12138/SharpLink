using System;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SharpLink.Abstractions;
using SharpLink.Client;
using SharpLink.Runtime;
using SharpLink.Sdk;
using SharpLink.Server;

namespace SharpLink.Benchmarks;

[RpcContract]
public interface IRetrySharedStopBenchmark : IService
{
    [NonCancellable, Idempotent]
    ValueTask<int> RetryAsync(int worker, int value);
}

[RpcService]
public sealed class RetrySharedStopBenchmarkService : IRetrySharedStopBenchmark
{
    private readonly long[] _first = new long[24];
    private int _failed, _succeeded, _backedOff;

    public ValueTask<int> RetryAsync(int worker, int value)
    {
        var now = Stopwatch.GetTimestamp();
        var first = Interlocked.Exchange(ref _first[worker], 0);
        if (first == 0)
        {
            Volatile.Write(ref _first[worker], now);
            Interlocked.Increment(ref _failed);
            throw new SharpLinkException(SharpLinkErrorCode.Unavailable, "A/B fixture: first attempt must fail");
        }
        if (Stopwatch.GetElapsedTime(first, now) >= TimeSpan.FromMilliseconds(3))
            Interlocked.Increment(ref _backedOff);
        Interlocked.Increment(ref _succeeded);
        return new(worker + value);
    }

    internal (int Failed, int Succeeded, int BackedOff) Capture()
        => (Volatile.Read(ref _failed), Volatile.Read(ref _succeeded), Volatile.Read(ref _backedOff));
}

internal static class RetrySharedStopPaired
{
    private static readonly TimeSpan Backoff = TimeSpan.FromMilliseconds(5);
    private const int Workers = 24;
    private const int BinUs = 125;
    private const int Bins = 2048;

    private sealed class Policy : ISharpLinkRetryPolicy
    {
        internal int Calls;
        internal int Invalid;
        public SharpLinkRetryDecision Evaluate(in SharpLinkRetryContext context)
        {
            Interlocked.Increment(ref Calls);
            if (context is { Attempt: 1, ErrorCode: SharpLinkErrorCode.Unavailable, ResponseObserved: true })
                return new(true, Backoff);
            Interlocked.Increment(ref Invalid);
            return default;
        }
    }

    private sealed class Admission : ISharpLinkEndpointAdmissionPolicy
    {
        internal int Acquired;
        internal int Reported;
        internal int Failed;
        internal int Invalid;
        public SharpLinkEndpointAdmissionDecision TryAcquire(in SharpLinkEndpointCandidate endpoint, in RpcMethodDescriptor method)
            => new(true, Interlocked.Increment(ref Acquired), null);

        public void Report(in SharpLinkEndpointOutcome outcome, long token)
        {
            Interlocked.Increment(ref Reported);
            if (outcome is { Kind: SharpLinkEndpointOutcomeKind.RemoteError, ErrorCode: SharpLinkErrorCode.Unavailable,
                    ResponseObserved: true })
                Interlocked.Increment(ref Failed);
            else if (token <= 0 || outcome is not { Kind: SharpLinkEndpointOutcomeKind.Success, ResponseObserved: true })
                Interlocked.Increment(ref Invalid);
        }
    }

    internal static Task RunAsync(string[] args) => args switch
    {
        ["server"] => ServerAsync(),
        ["client", var port, "24", var warm, var seconds]
            => ClientAsync(int.Parse(port), int.Parse(warm), int.Parse(seconds)),
        _ => throw new ArgumentException("server or client with port, worker slot, warm, measure"),
    };

    private static async Task ServerAsync()
    {
        var service = new RetrySharedStopBenchmarkService();
        var builder = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .UseHeartbeat(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(20));
        builder.ReplaceService<IRetrySharedStopBenchmark>(service);
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = (SharpLinkServer)builder.Build();
        await server.StartAsync();
        using var process = Process.GetCurrentProcess();
        Console.WriteLine($"BENCH_PORT {port}");
        if (Console.ReadLine() != "start") throw new InvalidOperationException("No start");
        var start = service.Capture();
        var alloc = GC.GetTotalAllocatedBytes(true);
        var cpu = process.TotalProcessorTime;
        Console.WriteLine("BENCH_STARTED");
        if (Console.ReadLine() != "stop") throw new InvalidOperationException("No stop");
        var endCpu = process.TotalProcessorTime;
        var endAlloc = GC.GetTotalAllocatedBytes(true);
        var end = service.Capture();
        Console.WriteLine("BENCH_RESULT " + JsonSerializer.Serialize(new
        {
            Failed = end.Failed - start.Failed,
            Succeeded = end.Succeeded - start.Succeeded,
            BackedOff = end.BackedOff - start.BackedOff,
            CpuMs = (endCpu - cpu).TotalMilliseconds,
            Allocated = endAlloc - alloc,
        }));
        await server.StopAsync(TimeSpan.FromSeconds(3));
    }

    private static async Task ClientAsync(int port, int warmSeconds, int measureSeconds)
    {
        var policy = new Policy();
        var admission = new Admission();
        var builder = SharpClientBuilder.Create()
            .UseEndpoint(new SharpLinkEndpoint { Id = "retry-benchmark", Address = new SharpLinkTcpAddress("127.0.0.1", port) },
                SharpLinkTransportFactories.Sockets())
            .UseHeartbeat(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(20))
            .UseTimeProvider(TimeProvider.System)
            .UseRequestTimeout(TimeSpan.FromSeconds(30));
        builder.UseRetry(o => { o.MaxAttempts = 2; o.InitialBackoff = o.MaxBackoff = Backoff; o.JitterRatio = 0; });
        builder.UseRetry(policy);
        builder.UseEndpointAdmission(admission);
        await using var client = builder.Build();
        using var setup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await client.ConnectAsync(setup.Token);
        var service = await BenchmarkEnvironment.PrepareServiceAsync<IRetrySharedStopBenchmark>(client, setup.Token);
        var histograms = Enumerable.Range(0, Workers).Select(static _ => new int[Bins]).ToArray();

        await MeasureAsync(warmSeconds, false);
        Console.WriteLine("BENCH_READY");
        if (Console.ReadLine() != "start") throw new InvalidOperationException("No start");
        var (calls, invalid, acquired, reported, failed, badAdmission) =
            (policy.Calls, policy.Invalid, admission.Acquired, admission.Reported, admission.Failed, admission.Invalid);
        using var process = Process.GetCurrentProcess();
        var alloc = GC.GetTotalAllocatedBytes(true);
        var cpu = process.TotalProcessorTime;
        var start = Stopwatch.GetTimestamp();
        var count = (await MeasureAsync(measureSeconds, true)).Sum();
        var elapsed = Stopwatch.GetElapsedTime(start);
        var endCpu = process.TotalProcessorTime;
        var endAlloc = GC.GetTotalAllocatedBytes(true);
        var histogram = new int[Bins];
        foreach (var h in histograms)
            for (var j = 0; j < histogram.Length; j++)
                histogram[j] += h[j];
        if (histogram.Sum() != count) throw new InvalidOperationException("Latency witness missing RPCs");
        double Quantile(double q)
        {
            var required = Math.Ceiling(count * q);
            var cumulative = 0;
            for (var j = 0; j < histogram.Length; j++)
            {
                cumulative += histogram[j];
                if (cumulative >= required) return (j + 1) * BinUs / 1000.0;
            }
            throw new InvalidOperationException("Invalid quantile");
        }
        Console.WriteLine("BENCH_RESULT " + JsonSerializer.Serialize(new
        {
            Count = count, WallMs = elapsed.TotalMilliseconds, CpuMs = (endCpu - cpu).TotalMilliseconds,
            Allocated = endAlloc - alloc, P50 = Quantile(.5), P90 = Quantile(.9),
            P99 = Quantile(.99), P999 = Quantile(.999), Overflow = histogram[^1],
            PolicyCalls = policy.Calls - calls, InvalidPolicy = policy.Invalid - invalid,
            Acquired = admission.Acquired - acquired, Reported = admission.Reported - reported,
            Failed = admission.Failed - failed, InvalidAdmission = admission.Invalid - badAdmission,
        }));
        _ = Console.ReadLine();
        await client.StopAsync();

        Task<int[]> MeasureAsync(int seconds, bool recordLatency)
        {
            var until = Stopwatch.GetTimestamp() + (long)seconds * Stopwatch.Frequency;
            return Task.WhenAll(Enumerable.Range(0, Workers).Select(worker => Task.Run(async () =>
            {
                var count = 0;
                while (Stopwatch.GetTimestamp() < until)
                {
                    var before = recordLatency ? Stopwatch.GetTimestamp() : 0;
                    var result = await service.RetryAsync(worker, 13);
                    if (result != worker + 13) throw new InvalidOperationException("Wrong response");
                    if (recordLatency)
                    {
                        var units = Stopwatch.GetElapsedTime(before).TotalMicroseconds / BinUs;
                        histograms[worker][(int)Math.Min(Bins - 1, units)]++;
                    }
                    count++;
                }
                return count;
            })));
        }
    }
}
