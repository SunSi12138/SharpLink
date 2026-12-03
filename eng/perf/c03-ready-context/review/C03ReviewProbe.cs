using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipelines;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SharpLink.Abstractions;
using SharpLink.Runtime;
using SharpLink.Server;

namespace SharpLink.Benchmarks;

// Evidence-only source copied into both exact benchmark worktrees. No shipping probe.
internal static class C03ReviewProbe
{
    internal static bool Backpressure { get; private set; }
    private static bool s_delayFlush;
    private const int OwnerCount = 8192;

    internal static async Task RunAsync(string[] args)
    {
        if (args.Length < 2 || Environment.Version.Major != 10)
            throw new ArgumentException("review probe: layout output | latency output sync|pending|backpressure concurrency");
        object receipt;
        if (args[0] == "layout" && args.Length == 2)
            receipt = Layout();
        else if (args[0] == "latency" && args.Length == 4)
            receipt = await Latency(args[2], int.Parse(args[3], System.Globalization.CultureInfo.InvariantCulture));
        else
            throw new ArgumentException("Invalid review probe arguments.");
        File.WriteAllText(args[1], JsonSerializer.Serialize(receipt, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine(args[1]);
    }

    private static object Layout()
    {
        var type = typeof(ServerCallCancellationState);
        var ctor = type.GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic, null, Type.EmptyTypes, null)!;
        var method = new DynamicMethod("NewOwnerForLayout", type, Type.EmptyTypes, type, skipVisibility: true);
        var il = method.GetILGenerator();
        il.Emit(OpCodes.Newobj, ctor);
        il.Emit(OpCodes.Ret);
        var make = method.CreateDelegate<Func<ServerCallCancellationState>>();
        var states = new ServerCallCancellationState?[OwnerCount];
        var locks = new Lock?[OwnerCount * 2];
        for (var i = 0; i < 32; i++)
        {
            GC.KeepAlive(make());
            GC.KeepAlive(new Lock());
        }
        var ownerBefore = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < states.Length; i++) states[i] = make();
        var ownerBytes = GC.GetAllocatedBytesForCurrentThread() - ownerBefore;
        var lockBefore = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < locks.Length; i++) locks[i] = new Lock();
        var lockBytes = GC.GetAllocatedBytesForCurrentThread() - lockBefore;
        if (ownerBytes % OwnerCount != 0 || lockBytes % locks.Length != 0 || ownerBytes <= lockBytes)
            throw new InvalidOperationException("Unstable fresh-owner/lock layout measurement.");
        Array.Clear(states);
        Array.Clear(locks);
        GC.KeepAlive(locks);

        var shards = (Array)type.GetField("PoolShards", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        var shardType = shards.GetType().GetElementType()!;
        var count = shardType.GetField("Count", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var items = shardType.GetField("_items", BindingFlags.Instance | BindingFlags.NonPublic)!;
        int CountPool()
        {
            var total = 0;
            foreach (var shard in shards)
                total += (int)count.GetValue(shard)!;
            return total;
        }
        var warm = ServerCallCancellationState.Rent(1, default, TimeProvider.System, default, default, false);
        warm.Dispose();
        var initialCount = CountPool();
        var heapBefore = GC.GetTotalMemory(true);
        var allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < states.Length; i++)
            states[i] = ServerCallCancellationState.Rent(i + 2, default, TimeProvider.System, default, default, false);
        var rentBytes = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
        var heapAllLive = GC.GetTotalMemory(true);
        for (var i = 0; i < states.Length; i++)
        {
            states[i]!.Dispose();
            states[i] = null;
        }
        var heapRetained = GC.GetTotalMemory(true);
        var retained = CountPool();
        if (retained != 4096 || states.Any(s => s is not null))
            throw new InvalidOperationException("Pool saturation bound mismatch.");
        var cleared = 0;
        foreach (var shard in shards)
        {
            var entries = (Array)items.GetValue(shard)!;
            foreach (var entry in entries)
            {
                if (entry is not ServerCallCancellationState state) continue;
                if (state.RequestId != 0 || state.InvocationToken.CanBeCanceled)
                    throw new InvalidOperationException("Idle pool state retains an invocation.");
                cleared++;
            }
        }
        if (cleared != retained) throw new InvalidOperationException("Pool census mismatch.");
        GC.KeepAlive(states);
        return new
        {
            Status = "LAYOUT_AND_SATURATION_VALID",
            Runtime = RuntimeInformation.FrameworkDescription,
            PointerSize = IntPtr.Size,
            FreshOwnerAllocations = OwnerCount,
            FreshOwnerAndLocksBytes = ownerBytes / OwnerCount,
            IndividualLockBytes = lockBytes / locks.Length,
            OwnerShallowBytesDerivedFromDirectAllocation = (ownerBytes - lockBytes) / OwnerCount,
            AllFreshOwnerBytes = ownerBytes,
            AllFreshLockBytes = lockBytes,
            InitialPoolCount = initialCount,
            PeakRented = OwnerCount,
            Retained = retained,
            ClearedRetained = cleared,
            RentThreadAllocatedBytes = rentBytes,
            HeapBefore = heapBefore,
            HeapAllLive = heapAllLive,
            HeapRetained = heapRetained,
            ApproximateRetainedHeapDelta = heapRetained - heapBefore,
            Note = "Shallow size derived from warmed direct constructor allocation minus two separately measured Lock objects; GC.GetTotalMemory is process-wide approximate live heap, not exact object graph size."
        };
    }

    private static async Task<object> Latency(string profile, int concurrency)
    {
        if (profile is not ("sync" or "pending" or "backpressure") || concurrency is not (1 or 8))
            throw new ArgumentException("Invalid latency profile.");
        Backpressure = profile == "backpressure";
        var suspend = profile != "sync";
        await using var fixture = await RpcAllocationBaselineFixture.CreateAsync(concurrency, suspend, true);
        Volatile.Write(ref s_delayFlush, Backpressure);
        var iterations = Backpressure ? 512 : 16384;
        await Window(fixture, concurrency, Backpressure ? 128 : 4096, suspend, Backpressure, false);
        var windows = new object[2];
        for (var i = 0; i < windows.Length; i++)
            windows[i] = await Window(fixture, concurrency, iterations, suspend, Backpressure, true);
        Volatile.Write(ref s_delayFlush, false);
        return new { Status = "LATENCY_DIAGNOSTIC_VALID", Runtime = RuntimeInformation.FrameworkDescription,
            Profile = profile, Concurrency = concurrency, IterationsPerWorker = iterations,
            Frequency = Stopwatch.Frequency, Windows = windows };
    }

    private static async Task<object> Window(RpcAllocationBaselineFixture fixture, int concurrency,
        int iterations, bool suspend, bool pressure, bool measured)
    {
        var before = fixture.WaitUntilDrained();
        if (!before.IsDrained) throw new InvalidOperationException("Initial drain failed.");
        var handlers = fixture.CaptureHandlerCounts();
        var raw = new long[concurrency][];
        var workers = new Task[concurrency];
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        for (var slot = 0; slot < concurrency; slot++)
        {
            var index = slot;
            raw[index] = new long[iterations];
            workers[index] = Work(index);
        }
        async Task Work(int slot)
        {
            await gate.Task.ConfigureAwait(false);
            for (var i = 0; i < iterations; i++)
            {
                var started = Stopwatch.GetTimestamp();
                if (await fixture.Rpc.AddAsync(slot, i).ConfigureAwait(false) != slot + i)
                    throw new InvalidOperationException("Incorrect RPC result.");
                raw[slot][i] = Stopwatch.GetTimestamp() - started;
            }
        }
        using var done = new CancellationTokenSource();
        var pressureSamples = 0;
        var peakActive = 0;
        // Diagnostic only: observe actual currently waiting send producers. This
        // snapshot is not a physical-drain certificate while ingress is open.
        async Task Monitor()
        {
            while (!done.IsCancellationRequested)
            {
                var state = fixture.CaptureDrainState();
                peakActive = Math.Max(peakActive, state.ServerConnectionCalls);
                if (pressure && !fixture.ReviewServerSession.CaptureBackpressuredSendDrain().IsCompleted)
                    pressureSamples++;
                await Task.Delay(1).ConfigureAwait(false);
            }
        }
        using var process = Process.GetCurrentProcess();
        var cpuStart = process.TotalProcessorTime.Ticks;
        var wallStart = Stopwatch.GetTimestamp();
        var monitor = Monitor();
        gate.SetResult();
        try { await Task.WhenAll(workers).WaitAsync(TimeSpan.FromMinutes(2)); }
        finally { done.Cancel(); await monitor.ConfigureAwait(false); }
        var final = fixture.WaitUntilDrained();
        var elapsed = Stopwatch.GetElapsedTime(wallStart).TotalSeconds;
        process.Refresh();
        var cpuTicks = process.TotalProcessorTime.Ticks - cpuStart;
        var actual = fixture.CaptureHandlerCounts().Since(handlers);
        var operations = concurrency * iterations;
        var expectedPending = suspend ? operations : 0;
        if (!final.IsDrained || actual.Calls != operations || actual.Registered != expectedPending ||
            actual.Published != expectedPending || actual.Consumed != expectedPending ||
            (measured && pressure && pressureSamples == 0))
            throw new InvalidOperationException($"Invalid latency receipt: {actual}, pressureSamples={pressureSamples}, drain={final}");
        var sorted = raw.SelectMany(x => x).Order().ToArray();
        double Quantile(double q) => sorted[(int)Math.Ceiling(q * sorted.Length) - 1] * 1e6 / Stopwatch.Frequency;
        return new { Operations = operations, HandlerCounts = actual, Initial = before, Final = final,
            PeakActiveSampled = peakActive, PendingSendSamples = pressureSamples, ElapsedSeconds = elapsed,
            Qps = operations / elapsed, CpuUsPerRpc = cpuTicks / (10.0 * operations),
            P50Us = Quantile(.5), P95Us = Quantile(.95), P99Us = Quantile(.99), P999Us = Quantile(.999),
            RawTicks = raw };
    }

    internal sealed class PressureListener : IServerTransportListener
    {
        private readonly SocketServerTransportListener _inner = new(new IPEndPoint(IPAddress.Loopback, 0), 512);
        public EndPoint? LocalEndPoint => _inner.LocalEndPoint;
        public async ValueTask<ITransportConnection> AcceptAsync(CancellationToken token = default)
            => new PressureConnection(await _inner.AcceptAsync(token).ConfigureAwait(false));
        public ValueTask DisposeAsync() => _inner.DisposeAsync();
    }

    private sealed class PressureConnection(ITransportConnection inner) : ITransportConnection
    {
        public string Id => inner.Id;
        public PipeReader Input => inner.Input;
        public PipeWriter Output { get; } = new PressureWriter(inner.Output);
        public EndPoint? LocalEndPoint => inner.LocalEndPoint;
        public EndPoint? RemoteEndPoint => inner.RemoteEndPoint;
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    private sealed class PressureWriter(PipeWriter inner) : PipeWriter
    {
        public override void Advance(int bytes) => inner.Advance(bytes);
        public override Memory<byte> GetMemory(int sizeHint = 0) => inner.GetMemory(sizeHint);
        public override Span<byte> GetSpan(int sizeHint = 0) => inner.GetSpan(sizeHint);
        public override void CancelPendingFlush() => inner.CancelPendingFlush();
        public override void Complete(Exception? exception = null) => inner.Complete(exception);
        public override async ValueTask<FlushResult> FlushAsync(CancellationToken token = default)
        {
            if (Volatile.Read(ref s_delayFlush))
                await Task.Delay(1, token).ConfigureAwait(false);
            return await inner.FlushAsync(token).ConfigureAwait(false);
        }
    }
}
