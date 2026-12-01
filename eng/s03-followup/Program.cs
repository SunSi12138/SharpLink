using System.Diagnostics;
using System.Net;
using System.IO.Compression;
using System.Text.Json;
using System.Threading.Tasks.Sources;
using SharpLink.Abstractions;
using SharpLink.Client;
using SharpLink.Sdk;
using SharpLink.Server;

int Items = int.Parse(args[6]);
int TimersPerStream = int.Parse(args[7]);
if (Items is not (1 or 32) || TimersPerStream < 1 || TimersPerStream > Items)
    throw new ArgumentOutOfRangeException(nameof(Items));
const int SamplesPerWorker = 1 << 20;
var mode = args[0];
bool pending = mode is "pending-timed" or "pending-untimed";
bool timed = mode is "pending-timed" or "sync-timed";
bool countTimers = args[4] == "count";
if (!(pending || timed)) throw new ArgumentOutOfRangeException(nameof(mode));
int workers = int.Parse(args[1]), warmSeconds = int.Parse(args[2]), measuredSeconds = int.Parse(args[3]);
if (workers is not (1 or 8) || warmSeconds < 1 || measuredSeconds < 1) throw new ArgumentException("bad workload");
using var watchdog = new CancellationTokenSource(TimeSpan.FromSeconds(warmSeconds + measuredSeconds + 45));
var clock = new CountingClock();
var service = new Probe(pending, timed);
var builder = SharpLinkServerBuilder.Create().EnableDetailedErrors()
    .UseTimeProvider(countTimers ? clock : TimeProvider.System)
    .UseTcp(0, IPAddress.Loopback).ReplaceService<IProbe>(service);
int port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
var server = builder.Build();
await server.StartAsync(watchdog.Token);
await using var client = SharpClientBuilder.Create().UseTcp("127.0.0.1", port)
    .DisableRequestTimeout().UseConnectionPool(o => { o.MinConnections = 1; o.MaxConnections = 1; }).Build();
try
{
    await client.ConnectAsync(watchdog.Token);
    var handle = client.CreateProxy<IProbe>();
    await handle.PrepareAsync(TimeSpan.FromSeconds(10), watchdog.Token);
    var samples = new long[workers][];
    for (int i = 0; i < workers; ++i)
    {
        samples[i] = new long[SamplesPerWorker];
        Array.Fill(samples[i], -1); // Pre-touch everything outside both windows.
    }
    using var proc = Process.GetCurrentProcess();
    var warm = await RunAsync(warmSeconds, false);
    var run = await RunAsync(measuredSeconds, true);
    var latency = new long[run.Streams];
    int position = 0;
    for (int i = 0; i < workers; ++i)
    {
        Array.Copy(samples[i], 0, latency, position, run.PerWorker[i]);
        position += run.PerWorker[i];
    }
    if (args.Length > 5)
    {
        using var file = File.Create(args[5]);
        using var zip = new GZipStream(file, CompressionLevel.Fastest);
        using var writer = new BinaryWriter(zip);
        writer.Write(Stopwatch.Frequency);
        writer.Write(latency.Length);
        foreach (long ticks in latency) writer.Write(ticks);
    }
    Array.Sort(latency);
    double Percentile(double p) => latency[(int)Math.Ceiling(p * latency.Length) - 1] * 1_000_000d / Stopwatch.Frequency;
    Console.WriteLine(JsonSerializer.Serialize(new
    {
        mode, workers, countTimers, items = Items, spin = Probe.ProducerSpins,
        warm, run, ops_s = run.Streams / run.ElapsedSeconds, items_s = run.Streams * Items / run.ElapsedSeconds,
        p50_us = Percentile(.5), p99_us = Percentile(.99),
        cpu_ns_op = run.CpuSeconds * 1_000_000_000 / run.Streams,
        b_item = run.Bytes / (double)(run.Streams * Items), runtime = Environment.Version.ToString()
    }));

    async Task<Window> RunAsync(int seconds, bool measured)
    {
        int[] completed = new int[workers];
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        long start = 0, end = 0;
        var tasks = new Task[workers];
        for (int i = 0; i < workers; ++i)
        {
            int worker = i;
            tasks[i] = WorkAsync(worker);
        }
        long calls = Interlocked.Read(ref service.Calls), disposed = Interlocked.Read(ref service.Disposed),
             registrations = Interlocked.Read(ref service.Pending), timers = Interlocked.Read(ref clock.Timers);
        long bytes = GC.GetTotalAllocatedBytes(precise: true);
        var cpu = proc.TotalProcessorTime;
        var gc = new[] { GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2) };
        start = Stopwatch.GetTimestamp();
        end = start + seconds * Stopwatch.Frequency;
        ready.SetResult();
        await Task.WhenAll(tasks).WaitAsync(watchdog.Token);
        long logicalEnd = Stopwatch.GetTimestamp();
        int streams = completed.Sum();
        if (streams == 0) throw new InvalidOperationException("No completed RPC");
        while (Interlocked.Read(ref service.Disposed) - disposed < streams)
        {
            if (Stopwatch.GetElapsedTime(logicalEnd) > TimeSpan.FromSeconds(2))
                throw new InvalidOperationException("Physical enumerators did not drain");
            await Task.Delay(1, watchdog.Token);
        }
        double cpuSpent = (proc.TotalProcessorTime - cpu).TotalSeconds;
        long allocated = GC.GetTotalAllocatedBytes(precise: true) - bytes;
        long drainEnd = Stopwatch.GetTimestamp();
        for (int i = 0; i < 3; ++i) gc[i] = GC.CollectionCount(i) - gc[i];

        long actualCalls = Interlocked.Read(ref service.Calls) - calls, actualDisposed = Interlocked.Read(ref service.Disposed) - disposed,
             actualPending = Interlocked.Read(ref service.Pending) - registrations, actualTimers = Interlocked.Read(ref clock.Timers) - timers;
        if (actualCalls != streams || actualDisposed != streams || actualPending != (pending ? (long)streams * Items : 0))
            throw new InvalidOperationException($"Incorrect physical outcome {streams}, {actualCalls}, {actualDisposed}, {actualPending}");
        if (countTimers && (pending && timed ? actualTimers < streams * (long)TimersPerStream * .99 || actualTimers > streams * (long)TimersPerStream : actualTimers != 0))
            throw new InvalidOperationException($"Wrong actual absolute timer count: {actualTimers}, streams: {streams}.");
        return new(streams, completed, Stopwatch.GetElapsedTime(start, drainEnd).TotalSeconds,
            Stopwatch.GetElapsedTime(logicalEnd, drainEnd).TotalMicroseconds, cpuSpent, allocated, gc,
            actualCalls, actualDisposed, actualPending, actualTimers);

        async Task WorkAsync(int worker)
        {
            await ready.Task.ConfigureAwait(false);
            while (Stopwatch.GetTimestamp() < end)
            {
                watchdog.Token.ThrowIfCancellationRequested();
                int index = completed[worker], seed = checked(index * workers + worker), seen = 0;
                long begin = Stopwatch.GetTimestamp();
                var stream = timed ? handle.Service.ReadTimed(Items, seed) : handle.Service.Read(Items, seed);
                await foreach (int item in stream.WithCancellation(watchdog.Token).ConfigureAwait(false))
                    if (item != seed + seen++) throw new InvalidOperationException("Invalid output or order");
                long elapsed = Stopwatch.GetTimestamp() - begin;
                if (seen != Items) throw new InvalidOperationException($"Bad item count: {seen}");
                if (measured)
                {
                    if (index == samples[worker].Length) throw new InvalidOperationException("Latency sample capacity exhausted");
                    samples[worker][index] = elapsed;
                }
                completed[worker] = index + 1;
            }
        }
    }
}
finally
{
    await client.StopAsync();
    await server.StopAsync(TimeSpan.Zero);
}

record Window(int Streams, int[] PerWorker, double ElapsedSeconds, double DrainUs, double CpuSeconds,
              long Bytes, int[] Gc, long Calls, long Disposed, long Pending, long Timers);

[RpcContract] public interface IProbe : IService
{
    [NonCancellable] IAsyncEnumerable<int> Read(int count, int seed);
    [SharpLink.Sdk.Timeout(30), NonCancellable] IAsyncEnumerable<int> ReadTimed(int count, int seed);
}

sealed class CountingClock : TimeProvider
{
    public long Timers;
    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan due, TimeSpan period)
    {
        Interlocked.Increment(ref Timers);
        return TimeProvider.System.CreateTimer(callback, state, due, period);
    }
}

sealed class Probe(bool pending, bool timed) : IProbe
{
    // Fixed synthetic producer work on a separate ThreadPool work item; lets the consumer
    // install its real timer race without sleeping, allocating, or using a virtual timer.
    public const int ProducerSpins = 3500;
    public long Calls, Pending, Disposed;
    public IAsyncEnumerable<int> ReadTimed(int count, int seed) => Read(count, seed);
    public IAsyncEnumerable<int> Read(int count, int seed)
    {
        if ((SharpLinkCallContext.Current?.LocalRpcDeadline.HasValue ?? false) != timed)
            throw new InvalidOperationException("Wrong effective server deadline");
        Interlocked.Increment(ref Calls);
        return new Enumerator(this, count, seed, pending);
    }

    sealed class Enumerator(Probe owner, int count, int seed, bool pending) :
        IAsyncEnumerable<int>, IAsyncEnumerator<int>, IValueTaskSource<bool>, IThreadPoolWorkItem
    {
        ManualResetValueTaskSourceCore<bool> core = new() { RunContinuationsAsynchronously = true };
        int issued;
        public int Current => seed + issued - 1;
        public IAsyncEnumerator<int> GetAsyncEnumerator(CancellationToken cancellationToken = default) => this;
        public ValueTask<bool> MoveNextAsync()
        {
            if (issued == count) return new(false);
            ++issued;
            if (!pending) return new(true);
            core.Reset();
            return new(this, core.Version);
        }
        public ValueTask DisposeAsync() { Interlocked.Increment(ref owner.Disposed); return default; }
        public bool GetResult(short token) => core.GetResult(token);
        public ValueTaskSourceStatus GetStatus(short token) => core.GetStatus(token);
        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        {
            core.OnCompleted(continuation, state, token, flags);
            Interlocked.Increment(ref owner.Pending);
            ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false);
        }
        public void Execute() { Thread.SpinWait(ProducerSpins); core.SetResult(true); }
    }
}
