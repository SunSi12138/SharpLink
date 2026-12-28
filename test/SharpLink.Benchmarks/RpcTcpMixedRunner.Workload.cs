using System;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;

namespace SharpLink.Benchmarks;

internal static partial class RpcTcpMixedRunner
{
    private readonly record struct Usage(
        double ElapsedMs, double CpuMs, long AllocatedBytes, long ThreadPoolCompletedWorkItems, int ThreadPoolThreadsAtEnd);

    private readonly record struct Snapshot(long Timestamp, TimeSpan Cpu, long Allocated, long Completed)
    {
        internal static Snapshot Read(Process process) => new(Stopwatch.GetTimestamp(),
            process.TotalProcessorTime, GC.GetTotalAllocatedBytes(precise: true), ThreadPool.CompletedWorkItemCount);

        internal Usage Since(Snapshot start) => new(
            Stopwatch.GetElapsedTime(start.Timestamp, Timestamp).TotalMilliseconds,
            (Cpu - start.Cpu).TotalMilliseconds, Allocated - start.Allocated, Completed - start.Completed,
            ThreadPool.ThreadCount);
    }

    private sealed record Result(long Started, long Succeeded, double CallsPerSecond,
        double P50Us, double P99Us, double P999Us);

    // Each worker owns its histogram until all workers join. Keep the top eight bits of
    // each tick count, bounding the downward error below 1/128 without clipping the tail.
    private sealed class Histogram
    {
        private readonly long[] _bins = new long[64 * 128];
        internal long Started;
        internal long Succeeded;
        internal long FirstStart;
        internal long LastEnd;

        internal void Reset()
        {
            Array.Clear(_bins);
            Started = Succeeded = FirstStart = LastEnd = 0;
        }

        internal void Record(long start, long end)
        {
            if (Succeeded == 0)
                FirstStart = start;
            LastEnd = end;
            var ticks = end - start;
            var shift = Math.Max(BitOperations.Log2((ulong)ticks) - 7, 0);
            _bins[(shift << 7) + (int)(ticks >> shift)]++;
            Succeeded++;
        }

        internal void Add(Histogram other)
        {
            FirstStart = Succeeded == 0 ? other.FirstStart : Math.Min(FirstStart, other.FirstStart);
            LastEnd = Math.Max(LastEnd, other.LastEnd);
            Started += other.Started;
            Succeeded += other.Succeeded;
            for (var i = 0; i < _bins.Length; i++)
                _bins[i] += other._bins[i];
        }

        internal Result? Summarize(double elapsedMs) => Succeeded == 0 ? null :
            new(Started, Succeeded, Succeeded * 1000d / elapsedMs, Percentile(500), Percentile(990), Percentile(999));

        private double Percentile(int perMille)
        {
            var rank = (Succeeded * perMille + 999) / 1000;
            for (var i = 0; i < _bins.Length; i++)
            {
                rank -= _bins[i];
                if (rank > 0)
                    continue;
                var shift = Math.Max((i >> 7) - 1, 0);
                var lower = (long)(i - (shift << 7)) << shift;
                return lower * 1_000_000d / Stopwatch.Frequency;
            }
            throw new InvalidOperationException("Missing latency samples.");
        }
    }

    private sealed class Window
    {
        private readonly Cell _cell;
        private readonly Histogram[] _workers;

        internal Window(Cell cell)
        {
            _cell = cell;
            _workers = Enumerable.Range(0, cell.Concurrency).Select(_ => new Histogram()).ToArray();
        }

        internal void Reset()
        {
            foreach (var worker in _workers)
                worker.Reset();
        }

        private bool IsStream(int index) => _cell.Mode == "streaming" || (_cell.Mode == "mixed" && (index & 1) != 0);

        private async Task RunWorkerAsync(IRpcTcpMixed rpc, Histogram worker, int index, bool warmup, Task<long> gate)
        {
            var stream = IsStream(index);
            var fixedCount = _cell.Smoke ? (warmup ? 4 : 16) : 0;
            var deadline = await gate.ConfigureAwait(false);
            while (true)
            {
                var start = Stopwatch.GetTimestamp();
                if (fixedCount > 0 ? worker.Started >= fixedCount : start >= deadline)
                    break;

                // Reserve six bits for the slot and one for the phase, so a delayed response
                // from any other call cannot pass even if the two phases have equal lengths.
                var key = (++worker.Started << 7) | (warmup ? 64L : 0L) | (uint)index;
                if (stream)
                {
                    var count = 0;
                    await foreach (var value in rpc.DownloadAsync(key).ConfigureAwait(false))
                    {
                        if (count >= RpcTcpMixedService.StreamLength ||
                            value != key * RpcTcpMixedService.StreamLength + count)
                            throw new InvalidOperationException($"Wrong stream item for {key} at {count}.");
                        count++;
                    }
                    if (count != RpcTcpMixedService.StreamLength)
                        throw new InvalidOperationException($"Truncated stream for {key}.");
                }
                else if (await rpc.EchoAsync(key).ConfigureAwait(false) != key)
                    throw new InvalidOperationException($"Wrong Unary result for {key}.");

                worker.Record(start, Stopwatch.GetTimestamp());
            }
        }

        internal async Task<Usage> RunAsync(IRpcTcpMixed rpc, Process process, bool warmup, CancellationToken cancellationToken)
        {
            var durationMs = warmup ? _cell.WarmupMs : _cell.DurationMs;
            var gate = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
            var all = Task.WhenAll(_workers.Select((worker, index) =>
                RunWorkerAsync(rpc, worker, index, warmup, gate.Task)));
            var start = Snapshot.Read(process);
            gate.SetResult(start.Timestamp + Stopwatch.Frequency * durationMs / 1000);
            await all.WaitAsync(cancellationToken).ConfigureAwait(false);
            var usage = Snapshot.Read(process).Since(start);
            if (_workers.Any(w => w.Started == 0 || w.Started != w.Succeeded))
                throw new InvalidOperationException("A worker missed the window or left a call incomplete.");
            return usage;
        }

        internal (Result? Unary, Result? Streaming) Summarize(double elapsedMs)
        {
            var unary = new Histogram();
            var streaming = new Histogram();
            for (var i = 0; i < _workers.Length; i++)
                (IsStream(i) ? streaming : unary).Add(_workers[i]);
            if (_cell.Mode == "mixed" &&
                (unary.FirstStart >= streaming.LastEnd || streaming.FirstStart >= unary.LastEnd))
                throw new InvalidOperationException("Unary and streaming workers did not overlap.");
            return (unary.Summarize(elapsedMs), streaming.Summarize(elapsedMs));
        }
    }
}
