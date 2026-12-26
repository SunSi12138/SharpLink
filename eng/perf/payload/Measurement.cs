using System.Diagnostics;

namespace SharpLink.PayloadBenchmarks;

internal sealed record Scenario(string Id, int LogicalBytes, Func<Measurement, Task> Execute,
    int? SharpPackBytes = null);

internal sealed class Measurement(Scenario scenario, bool full)
{
    private readonly List<object> _samples = [];
    private readonly int _operations = full ? Math.Clamp((8 << 20) / scenario.LogicalBytes, 128, 4096) : 4;
    private int Warmup => full ? Math.Clamp(_operations / 8, 16, 128) : 2;

    internal async Task MeasureAsync<T>(Func<ValueTask<T>> invoke, Func<T, bool> validate,
        Func<int, object>? checkWindow = null)
    {
        for (int i = 0; i < Warmup; i++)
            if (!validate(await invoke()))
                throw new InvalidDataException($"Warmup failed for {scenario.Id} at {i}.");
        checkWindow?.Invoke(Warmup);

        for (int sample = 0; sample < (full ? 5 : 1); sample++)
        {
            long[] ticks = new long[_operations];
            int gen0 = GC.CollectionCount(0), gen1 = GC.CollectionCount(1), gen2 = GC.CollectionCount(2);
            long allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
            long start = Stopwatch.GetTimestamp();
            for (int i = 0; i < ticks.Length; i++)
            {
                long begin = Stopwatch.GetTimestamp();
                var result = await invoke();
                ticks[i] = Stopwatch.GetTimestamp() - begin;
                if (!validate(result))
                    throw new InvalidDataException($"{scenario.Id} mismatch in sample {sample} at {i}.");
            }
            long elapsed = Stopwatch.GetTimestamp() - start;
            long allocatedAfter = GC.GetTotalAllocatedBytes(precise: true);
            int[] collections = [GC.CollectionCount(0) - gen0, GC.CollectionCount(1) - gen1,
                GC.CollectionCount(2) - gen2];
            var witness = checkWindow?.Invoke(_operations);
            if (elapsed <= 0 || allocatedAfter < allocatedBefore)
                throw new InvalidDataException($"Invalid counters in {scenario.Id}.");
            long[] sorted = ticks.Order().ToArray();
            double ops = _operations * (double)Stopwatch.Frequency / elapsed;
            double Percentile(int p) => sorted[(_operations * p + 99) / 100 - 1]
                * 1_000_000d / Stopwatch.Frequency;
            _samples.Add(new
            {
                sample, operations = _operations, elapsedTicks = elapsed, latencyTicks = ticks,
                operationsPerSecond = ops, logicalMiBPerSecond = ops * scenario.LogicalBytes / (1 << 20),
                p50Us = Percentile(50), p99Us = Percentile(99),
                allocatedBefore, allocatedAfter,
                allocatedBytesPerOperation = (allocatedAfter - allocatedBefore) / (double)_operations,
                collections, witness
            });
        }
    }

    internal async Task<object> RunAsync()
    {
        await scenario.Execute(this).WaitAsync(TimeSpan.FromMinutes(3));
        return new { scenario.Id, scenario.LogicalBytes, scenario.SharpPackBytes, Warmup, samples = _samples };
    }
}
