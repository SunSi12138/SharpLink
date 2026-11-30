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

    var concurrency = int.Parse(args[0]);
    var warm = int.Parse(args[1]);
    var count = int.Parse(args[2]);
    var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    int warmed = 0;
    int observedPending = 0;
    var samples = new long[checked(concurrency * count)];
    var jobs = new Task[concurrency];
    var gen0 = GC.CollectionCount(0);
    var gen1 = GC.CollectionCount(1);
    var gen2 = GC.CollectionCount(2);
    for (int i = 0; i < concurrency; i++)
        jobs[i] = RunWorker(i);
    var allDone = Task.WhenAll(jobs);
    await started.Task.WaitAsync(limit.Token);
    gen0 = GC.CollectionCount(0);
    gen1 = GC.CollectionCount(1);
    gen2 = GC.CollectionCount(2);
    var bytes = GC.GetTotalAllocatedBytes(precise: true);
    long start = Stopwatch.GetTimestamp();
    gate.TrySetResult();
    await allDone.WaitAsync(limit.Token);
    var elapsed = Stopwatch.GetElapsedTime(start).TotalSeconds;
    var allocated = GC.GetTotalAllocatedBytes(precise: true) - bytes;
    gen0 = GC.CollectionCount(0) - gen0;
    gen1 = GC.CollectionCount(1) - gen1;
    gen2 = GC.CollectionCount(2) - gen2;
    Array.Sort(samples);
    double ToUs(double ticks) => ticks * 1_000_000d / Stopwatch.Frequency;
    long p99 = samples[(int)Math.Ceiling(samples.Length * .99) - 1];
    Console.WriteLine(FormattableString.Invariant($"workers={concurrency} n={samples.Length} pending={observedPending} seconds={elapsed:F6} ops_s={samples.Length / elapsed:F2} p50_us={ToUs(samples[samples.Length / 2]):F3} p99_us={ToUs(p99):F3} allocated={allocated} b_op={(double)allocated / samples.Length:F4} gen0={gen0} gen1={gen1} gen2={gen2}"));

    async Task RunWorker(int worker)
    {
        for (int i = 0; i < warm; i++)
            await proxy.AckAsync();
        if (Interlocked.Increment(ref warmed) == concurrency) started.TrySetResult();
        await gate.Task;
        var offset = worker * count;
        var mine = 0;
        for (int i = 0; i < count; i++)
        {
            long callStart = Stopwatch.GetTimestamp();
            var pending = proxy.AckAsync();
            if (!pending.IsCompleted) mine++;
            await pending;
            samples[offset + i] = Stopwatch.GetTimestamp() - callStart;
        }
        Interlocked.Add(ref observedPending, mine);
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
