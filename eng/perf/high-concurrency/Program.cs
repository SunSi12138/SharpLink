using System;
using System.Diagnostics;
using System.Globalization;
using System.IO.Pipelines;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;
using SharpLink.Abstractions;
using SharpLink.Runtime;

namespace SharpLink.Benchmarks;

// Entry point only in the disposable benchmark builds produced by run.py.
public static class Program
{
    public static async Task Main(string[] args)
    {
        var workload = args[0];
        var concurrency = int.Parse(args[1], CultureInfo.InvariantCulture);
        var warmup = int.Parse(args[2], CultureInfo.InvariantCulture);
        var samples = int.Parse(args[3], CultureInfo.InvariantCulture);
        if (!BitConverter.IsLittleEndian || workload is not ("unary" or "pump") ||
            concurrency <= 0 || warmup <= 0 || samples <= 0 ||
            warmup % concurrency != 0 || samples % concurrency != 0)
            throw new ArgumentException("Invalid probe configuration.");

        await using var unary = workload == "unary"
            ? await RpcAllocationBaselineFixture.CreateAsync(concurrency, suspendHandler: false, timed: false)
            : null;
        await using var pump = workload == "pump" ? new Pump() : null;
#if SHARPLINK_SCHEDULING
        // Prime the native call and ThreadPool counters outside both windows.
        _ = SchedulingSnapshot.Capture();
#else
        using var process = Process.GetCurrentProcess();
#endif
        var ticks = new long[checked(warmup + samples)];
        var first = await Measure(0, warmup);
        var steady = await Measure(warmup, samples);
        using (var output = new FileStream(args[4], FileMode.CreateNew))
            output.Write(MemoryMarshal.AsBytes(ticks.AsSpan()));
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            workload, concurrency, runtime = Environment.Version.ToString(),
            logicalProcessors = Environment.ProcessorCount, serverGc = GCSettings.IsServerGC,
            tickHz = Stopwatch.Frequency, warmup = first, steady
        }));

        async Task<object> Measure(int offset, int n)
        {
            var calls = unary?.CaptureHandlerCounts().Calls ?? 0;
            var received = pump?.Bytes ?? 0;
            var reads = pump?.Reads ?? 0;
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var workers = new Task[concurrency];
            var count = n / concurrency;
            for (var i = 0; i < concurrency; i++)
            {
                var index = offset + i * count;
                workers[i] = unary != null
                    ? Add(unary.Rpc, i, start.Task, ticks, index, count)
                    : Send(pump!, start.Task, ticks, index, count);
            }
            var all = Task.WhenAll(workers);
#if SHARPLINK_SCHEDULING
            var before = SchedulingSnapshot.Capture();
#else
            process.Refresh();
            var cpu = process.TotalProcessorTime;
            var gen0 = GC.CollectionCount(0);
            var locks = Monitor.LockContentionCount;
            var bytes = GC.GetTotalAllocatedBytes(precise: true);
#endif
            var t0 = Stopwatch.GetTimestamp();
            start.SetResult();
            await all.ConfigureAwait(false);
            var elapsedTicks = Stopwatch.GetTimestamp() - t0;
#if SHARPLINK_SCHEDULING
            var after = SchedulingSnapshot.Capture();
#else
            var allocatedBytes = GC.GetTotalAllocatedBytes(precise: true) - bytes;
            var contentions = Monitor.LockContentionCount - locks;
            var collections = GC.CollectionCount(0) - gen0;
            process.Refresh();
            var cpuTicks = (process.TotalProcessorTime - cpu).Ticks;
#endif

            if (unary != null)
            {
                var drain = unary.WaitUntilDrained();
                calls = unary.CaptureHandlerCounts().Calls - calls;
                if (!drain.IsDrained || calls != n)
                    throw new InvalidOperationException($"RPC calls={calls}, expected={n}, drain={drain}");
            }
            else
            {
                pump!.CheckIdle();
                received = pump.Bytes - received;
                reads = pump.Reads - reads;
                if (received != (long)n * ProtocolV2Constants.HeaderBytes || reads <= 0)
                    throw new InvalidOperationException($"Unexpected pump bytes={received}, reads={reads}");
            }

            return new
            {
                n, elapsedTicks,
#if SHARPLINK_SCHEDULING
                scheduling = after.Since(before),
#else
                cpuTicks, allocatedBytes, contentions, collections,
#endif
                calls, received, reads, frameBytes = ProtocolV2Constants.HeaderBytes
            };
        }
    }

    private static async Task Add(IRpcAllocationBaseline rpc, int worker, Task start, long[] ticks, int index, int count)
    {
        await start.ConfigureAwait(false);
        for (var j = 0; j < count; j++)
        {
            var t0 = Stopwatch.GetTimestamp();
            var value = await rpc.AddAsync(worker, j).ConfigureAwait(false);
            ticks[index + j] = Stopwatch.GetTimestamp() - t0;
            if (value != worker + j)
                throw new InvalidOperationException("Incorrect Add result.");
        }
    }

    private static async Task Send(Pump pump, Task start, long[] ticks, int index, int count)
    {
        await start.ConfigureAwait(false);
        for (var j = 0; j < count; j++)
        {
            var t0 = Stopwatch.GetTimestamp();
            var writer = pump.Context.Buffers.Rent();
            writer.WritePacket(ProtocolV2FrameType.Response, ProtocolV2FrameFlags.None, (ulong)(index + j + 1));
            await pump.Session.SendPacketAndFlushAsync(writer).ConfigureAwait(false);
            ticks[index + j] = Stopwatch.GetTimestamp() - t0;
        }
    }

    private sealed class Pump : IAsyncDisposable
    {
        private readonly Pipe _input = new();
        // A nonempty flush waits for the reader to consume the batch.
        private readonly Pipe _output = new(new PipeOptions(pauseWriterThreshold: 1, resumeWriterThreshold: 1));
        private readonly Task _reader;
        internal readonly SharpLinkRuntimeContext Context = new SharpLinkRuntimeContextBuilder()
            .Configure(options => options.PerformanceProfile = SharpLinkPerformanceProfile.Balanced)
            .Build(includeGeneratedAssemblyCatalog: false);
        internal readonly RpcSession Session;
        internal long Bytes;
        internal long Reads;

        internal Pump()
        {
            Session = new RpcSession(
                new ProbeTransportConnection("concurrency", _input.Reader, _output.Writer),
                new RpcSessionCreationOptions(RpcSessionRole.Client, Context));
            if (!Session.TryCompleteHandshake(new NegotiatedSessionOptions(
                    ProtocolV2Constants.MinorVersion, ProtocolV2Capabilities.None,
                    Context.Protocol.MaxFramePayloadBytes, Context.FlowControl.StreamReceiveWindowBytes,
                    Context.FlowControl.ConnectionReceiveWindowBytes)))
                throw new InvalidOperationException("Probe handshake failed.");
            _reader = DrainAsync();
        }

        internal void CheckIdle()
        {
            if (!SpinWait.SpinUntil(() => Session.HasPendingSendPumpIdleWait && Session.QueuedSendBytes == 0,
                    TimeSpan.FromSeconds(5)) || !Session.CanAcceptCalls)
                throw new InvalidOperationException("Pump failed to drain on the original session.");
        }

        private async Task DrainAsync()
        {
            while (true)
            {
                var read = await _output.Reader.ReadAsync().ConfigureAwait(false);
                Bytes += read.Buffer.Length;
                Reads++;
                _output.Reader.AdvanceTo(read.Buffer.End);
                if (read.IsCompleted)
                    return;
            }
        }

        public async ValueTask DisposeAsync()
        {
            await Session.DisposeAsync().ConfigureAwait(false);
            await _output.Writer.CompleteAsync().ConfigureAwait(false);
            await _reader.ConfigureAwait(false);
            await _output.Reader.CompleteAsync().ConfigureAwait(false);
            await _input.Writer.CompleteAsync().ConfigureAwait(false);
            await _input.Reader.CompleteAsync().ConfigureAwait(false);
            Context.Dispose();
        }
    }
}
