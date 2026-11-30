using System.Diagnostics;
using System.Net;
using SharpLink.Abstractions;
using SharpLink.Client;
using SharpLink.Sdk;
using SharpLink.Server;

using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(90));
var service = new AckBenchService();
var serverBuilder = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
    .ReplaceService<IAckBenchService>(service);
int port = ((IPEndPoint)serverBuilder.Transport!.LocalEndPoint!).Port;
var server = serverBuilder.Build();
await server.StartAsync(limit.Token);
await using var client = SharpClientBuilder.Create().UseTcp("127.0.0.1", port).DisableRequestTimeout().Build();
try
{
    await client.ConnectAsync(limit.Token);
    var handle = client.CreateProxy<IAckBenchService>();
    await handle.PrepareAsync(TimeSpan.FromSeconds(10), limit.Token);
    var proxy = handle.Service;
    if (args is ["--check"])
    {
        await Check(proxy, service, limit.Token);
        return;
    }

    if (args is not ["--long-c1"])
        throw new ArgumentException("expected --check or --long-c1");

    await MeasureLongC1().WaitAsync(limit.Token);

    async Task MeasureLongC1()
    {
        const int warmSeconds = 20;
        const int measureSeconds = 30;
        // Fixed cap: fail the run instead of changing precision, truncating, or allocating mid-window.
        // Touch all pages before warmup so demand-zero faulting is not charged to the measured arm.
        const int capacity = 1 << 23;
        var samples = new long[capacity];
        Array.Fill(samples, -1L);
        using var process = Process.GetCurrentProcess();
        _ = process.TotalProcessorTime; // warm the process CPU clock before the window
        long warmStart = Stopwatch.GetTimestamp();
        long warmEnd = warmStart + warmSeconds * Stopwatch.Frequency;
        long warmedAt;
        int warmN = 0;
        do
        {
            await proxy.AckAsync();
            warmN++;
            warmedAt = Stopwatch.GetTimestamp();
        } while (warmedAt < warmEnd);
        double warmElapsed = Stopwatch.GetElapsedTime(warmStart, warmedAt).TotalSeconds;

        int gen0 = GC.CollectionCount(0);
        int gen1 = GC.CollectionCount(1);
        int gen2 = GC.CollectionCount(2);
        long bytes = GC.GetTotalAllocatedBytes(precise: true);
        TimeSpan cpuBefore = process.TotalProcessorTime;
        long start = Stopwatch.GetTimestamp();
        long end = start + measureSeconds * Stopwatch.Frequency;
        long completedAt;
        int n = 0;
        int pendingObserved = 0;
        do
        {
            if (n == capacity)
                throw new InvalidOperationException("fixed latency sample capacity exceeded");
            long callStart = Stopwatch.GetTimestamp();
            var pending = proxy.AckAsync();
            if (!pending.IsCompleted) pendingObserved++;
            await pending;
            completedAt = Stopwatch.GetTimestamp();
            samples[n++] = completedAt - callStart;
        } while (completedAt < end);
        var elapsed = Stopwatch.GetElapsedTime(start, completedAt).TotalSeconds;
        TimeSpan cpuUsed = process.TotalProcessorTime - cpuBefore;
        bytes = GC.GetTotalAllocatedBytes(precise: true) - bytes;
        gen0 = GC.CollectionCount(0) - gen0;
        gen1 = GC.CollectionCount(1) - gen1;
        gen2 = GC.CollectionCount(2) - gen2;
        Array.Sort(samples, 0, n);
        double ToUs(double ticks) => ticks * 1_000_000d / Stopwatch.Frequency;
        long p99 = samples[(int)Math.Ceiling(n * .99) - 1];
        Console.WriteLine(FormattableString.Invariant($"workers=1 warm_n={warmN} warm_s={warmElapsed:F9} n={n} pending={pendingObserved} seconds={elapsed:F9} ops_s={n / elapsed:F2} p50_us={ToUs(samples[n / 2]):F3} p99_us={ToUs(p99):F3} allocated={bytes} b_op={(double)bytes / n:F4} cpu_ms={cpuUsed.TotalMilliseconds:F6} cpu_ns_op={cpuUsed.TotalMilliseconds * 1_000_000d / n:F3} gen0={gen0} gen1={gen1} gen2={gen2}"));
    }
}
finally
{
    service.Release.TrySetResult();
    await client.StopAsync();
    await server.StopAsync(TimeSpan.Zero);
}

static async Task Check(IAckBenchService proxy, AckBenchService service, CancellationToken deadline)
{
    var quick = proxy.AckAsync();
    await quick.AsTask().WaitAsync(deadline);

    service.Reset();
    var held = proxy.HeldAsync(deadline);
    await service.Entered.Task.WaitAsync(deadline);
    Require(!held.IsCompleted, "held acknowledgement must be pending");
    service.Release.TrySetResult();
    await held.AsTask().WaitAsync(deadline);

    service.Reset();
    var faulted = proxy.HeldAsync(deadline);
    await service.Entered.Task.WaitAsync(deadline);
    Require(!faulted.IsCompleted, "fault acknowledgement must be pending");
    service.Release.TrySetException(new InvalidOperationException("remote fault marker"));
    try { await faulted.AsTask().WaitAsync(deadline); throw new InvalidOperationException("fault was lost"); }
    catch (SharpLinkException ex) when (ex.Code == SharpLinkErrorCode.Internal) { }

    service.Reset();
    using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(deadline);
    var cancellation = proxy.HeldAsync(cancelled.Token);
    await service.Entered.Task.WaitAsync(deadline);
    Require(!cancellation.IsCompleted, "cancelled acknowledgement must be pending before cancel");
    cancelled.Cancel();
    try { await cancellation.AsTask().WaitAsync(deadline); throw new InvalidOperationException("cancellation was lost"); }
    catch (OperationCanceledException ex) when (ex.CancellationToken == cancelled.Token) { }
    service.Release.TrySetResult();

    service.Reset();
    var timeout = proxy.HeldWithDeadlineAsync(deadline);
    await service.Entered.Task.WaitAsync(deadline);
    Require(!timeout.IsCompleted, "timeout acknowledgement must be pending before deadline");
    try { await timeout.AsTask().WaitAsync(deadline); throw new InvalidOperationException("timeout was lost"); }
    catch (SharpLinkException ex) when (ex.Code == SharpLinkErrorCode.DeadlineExceeded) { }
    service.Release.TrySetResult();
    await proxy.AckAsync().AsTask().WaitAsync(deadline);
    Console.WriteLine("tcp controls: prepared success, held success, held remote failure, in-flight cancellation token, RPC deadline and subsequent healthy connection pass");

    static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}

[RpcContract]
public interface IAckBenchService : IService
{
    [NonCancellable] ValueTask AckAsync();
    ValueTask HeldAsync(CancellationToken cancellationToken);
    [SharpLink.Sdk.TimeoutAttribute(0.2)] ValueTask HeldWithDeadlineAsync(CancellationToken cancellationToken);
}

public sealed class AckBenchService : IAckBenchService
{
    public TaskCompletionSource Entered { get; private set; } = NewSource();
    public TaskCompletionSource Release { get; private set; } = NewSource();
    public void Reset() { Entered = NewSource(); Release = NewSource(); }
    private static TaskCompletionSource NewSource() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    public ValueTask AckAsync() => ValueTask.CompletedTask;
    public ValueTask HeldAsync(CancellationToken cancellationToken)
    {
        var release = Release.Task;
        Entered.TrySetResult();
        return new ValueTask(release.WaitAsync(cancellationToken));
    }
    public ValueTask HeldWithDeadlineAsync(CancellationToken cancellationToken) => HeldAsync(cancellationToken);
}
