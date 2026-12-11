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
public interface IRegisteredAttemptTagBench : IService
{
    [NonCancellable]
    [Idempotent]
    ValueTask<int> AddAsync(int left, int right);
}

internal sealed class RegisteredAttemptTagService : IRegisteredAttemptTagBench
{
    internal int Completed;
    public ValueTask<int> AddAsync(int left, int right)
    {
        Interlocked.Increment(ref Completed);
        return ValueTask.FromResult(left + right);
    }
}

internal static class RegisteredAttemptTagBench
{
    private const int Workers = 4;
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
        var service = new RegisteredAttemptTagService();
        var builder = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .UseHeartbeat(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(20))
            .ReplaceService<IRegisteredAttemptTagBench>(service);
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = (SharpLinkServer)builder.Build();
        await server.StartAsync();
        using var process = Process.GetCurrentProcess();
        Console.WriteLine($"BENCH_PORT {port}");
        if (Console.ReadLine() != "start") throw new InvalidOperationException("missing start");
        var before = Volatile.Read(ref service.Completed);
        var alloc = GC.GetTotalAllocatedBytes(true);
        var cpu = process.TotalProcessorTime;
        Console.WriteLine("BENCH_STARTED");
        if (Console.ReadLine() != "stop") throw new InvalidOperationException("missing stop");
        var afterCpu = process.TotalProcessorTime;
        var afterAlloc = GC.GetTotalAllocatedBytes(true);
        Console.WriteLine("BENCH_RESULT " + JsonSerializer.Serialize(new
        {
            Success = Volatile.Read(ref service.Completed) - before,
            CpuMs = (afterCpu - cpu).TotalMilliseconds, Allocated = afterAlloc - alloc,
        }));
        await server.StopAsync(TimeSpan.FromSeconds(3));
    }

    private static async Task ClientAsync(int port, int warm, int duration)
    {
        using var setup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var client = SharpClientBuilder.Create().UseTcp("127.0.0.1", port)
            .UseHeartbeat(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(20))
            .DisableRequestTimeout()
            .UseRetry(options =>
            {
                options.MaxAttempts = 2;
                options.InitialBackoff = TimeSpan.Zero;
                options.MaxBackoff = TimeSpan.Zero;
                options.JitterRatio = 0;
            }).Build();
        await client.ConnectAsync(setup.Token);
        var service = await BenchmarkEnvironment.PrepareServiceAsync<IRegisteredAttemptTagBench>(client, setup.Token);
        var activitySource = SharpLinkTelemetry.ClientActivitySource;
        var logical = 0;
        var attempt = 0;
        var invalid = 0;
        var reused = 0;
        if (activitySource.HasListeners())
            throw new InvalidOperationException("standalone probe already had another diagnostic listener");
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => ReferenceEquals(source, activitySource),
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            SampleUsingParentId = static (ref ActivityCreationOptions<string> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                if (!activity.IsAllDataRequested) Interlocked.Increment(ref invalid);
                else if (activity.OperationName == "sharplink.rpc") Interlocked.Increment(ref logical);
                else if (activity.OperationName == "sharplink.rpc.attempt" &&
                         activity.GetTagItem("rpc.sharplink.attempt") is int ordinal && ordinal == 1)
                {
                    Interlocked.Increment(ref attempt);
                    var parent = activity.Parent;
                    var contract = activity.GetTagItem("rpc.sharplink.contract_id");
                    var method = activity.GetTagItem("rpc.sharplink.method_id");
                    var parentContract = parent?.GetTagItem("rpc.sharplink.contract_id");
                    var parentMethod = parent?.GetTagItem("rpc.sharplink.method_id");
                    if (parent?.OperationName != "sharplink.rpc" ||
                        contract is not long || method is not long || !Equals(contract, parentContract) || !Equals(method, parentMethod))
                        Interlocked.Increment(ref invalid);
                    else if (ReferenceEquals(contract, parentContract) && ReferenceEquals(method, parentMethod))
                        Interlocked.Increment(ref reused);
                }
                else Interlocked.Increment(ref invalid);
            },
        };
        ActivitySource.AddActivityListener(listener);
        var hist = Enumerable.Range(0, Workers).Select(static _ => new int[BinCount]).ToArray();
        await MeasureAsync(warm, captureLatency: false);
        Console.WriteLine("BENCH_READY");
        if (Console.ReadLine() != "start") throw new InvalidOperationException("missing start");
        using var process = Process.GetCurrentProcess();
        var alloc = GC.GetTotalAllocatedBytes(true);
        var cpu = process.TotalProcessorTime;
        var logicalBefore = Volatile.Read(ref logical);
        var attemptBefore = Volatile.Read(ref attempt);
        var invalidBefore = Volatile.Read(ref invalid);
        var reusedBefore = Volatile.Read(ref reused);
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
            Count = done, Logical = Volatile.Read(ref logical) - logicalBefore,
            Attempt = Volatile.Read(ref attempt) - attemptBefore, Invalid = Volatile.Read(ref invalid) - invalidBefore,
            RegisteredTagPairReuse = Volatile.Read(ref reused) - reusedBefore,
            WallMs = elapsed.TotalMilliseconds, CpuMs = (endCpu - cpu).TotalMilliseconds,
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
