using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using SharpLink.Abstractions;
using SharpLink.Client;

namespace SharpLink.Benchmarks;

internal static partial class ClusterStudy
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);
    private const int NodeCount = 4;
    private const int Width = 2;
    private const int DelayMs = 2;
    private const int SlowBit = NodeCount * Width;
    private enum Policy { PowerOfTwo, RoundRobin, SharedCursor, ProcessorCursor }
    private enum Phase { Steady, Slow, Removed, Recovered }

    internal static async Task RunAsync(string[] args)
    {
#if !SHARPLINK_RELEASE_BUILD
        await Task.CompletedTask;
        throw new InvalidOperationException("Build the benchmark project in Release.");
#else
        if (args.Length is < 1 or > 3)
            throw new ArgumentException("--cluster-study path.json [operationsPerWorker] [rounds]");
        int operations = args.Length > 1 ? int.Parse(args[1], CultureInfo.InvariantCulture) : 256;
        int rounds = args.Length > 2 ? int.Parse(args[2], CultureInfo.InvariantCulture) : 2;
        if (operations is < 64 or > 8192 || rounds is < 1 or > 10)
            throw new ArgumentOutOfRangeException(nameof(args), "Use 64..8192 operations and 1..10 rounds.");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(args[0]))!);
        await using var file = new FileStream(args[0], FileMode.CreateNew, FileAccess.Write);
        var rows = new List<Result>();
        Console.WriteLine("round phase c policy calls qps p99_us process_B/op max/mean nodes connections");
        for (var round = 1; round <= rounds; round++)
        {
            await using var fixture = new Fixture();
            await fixture.StartAsync();
            var policies = Enum.GetValues<Policy>();
            if ((round & 1) == 0)
                Array.Reverse(policies);
            foreach (var phase in Enum.GetValues<Phase>())
            {
                await fixture.EnterAsync(phase);
                foreach (var concurrency in new[] { 8, 32, 64 })
                foreach (var policy in policies)
                {
                    var cursor = Apply(fixture.Client, policy);
                    await SampleAsync(fixture, phase, concurrency, 32, round, policy, cursor);
                    var row = await SampleAsync(fixture, phase, concurrency, operations, round, policy, cursor);
                    rows.Add(row);
                    Console.WriteLine(FormattableString.Invariant(
                        $"{round} {phase} {concurrency} {policy} {row.Calls} {row.Qps:F0} {row.P99Us:F2} {row.BytesPerCall:F2} {row.NodeMaxOverMean:F3} {string.Join(",", row.Nodes)} {string.Join(",", row.Connections)}"));
                }
            }
        }
        await JsonSerializer.SerializeAsync(file, new
        {
            schema = "cluster-study-v1", runtime = Environment.Version.ToString(),
            processors = Environment.ProcessorCount, frequency = Stopwatch.Frequency,
            operations, rounds, warmupPerWorker = 32, delayMs = DelayMs, rows
        }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true });
#endif
    }

    private static CursorSelector? Apply(SharpLinkClient client, Policy policy)
    {
        if (policy is Policy.PowerOfTwo or Policy.RoundRobin)
        {
            client.UpdateLoadBalancing(policy == Policy.PowerOfTwo
                ? SharpLinkLoadBalancingStrategy.PowerOfTwoChoices : SharpLinkLoadBalancingStrategy.RoundRobin);
            return null;
        }
        var cursor = new CursorSelector(policy == Policy.ProcessorCursor);
        client.UpdateEndpointSelector(cursor);
        return cursor;
    }

    // Use identical callback dispatch, cursor kernel and padding in both experimental arms.
    private sealed class CursorSelector(bool sharded) : ISharpLinkEndpointSelector
    {
        private const int Stride = 32;
        private readonly int _shards = sharded ? Environment.ProcessorCount : 1;
        private readonly int[] _cursors = new int[(sharded ? Environment.ProcessorCount : 1) * Stride];

        internal int[] Snapshot() => Enumerable.Range(0, _shards)
            .Select(i => Volatile.Read(ref _cursors[i * Stride])).ToArray();

        public int Select(in SharpLinkEndpointSelectionContext context)
        {
            var slot = _shards == 1 ? 0 : Thread.GetCurrentProcessorId() % _shards;
            return EndpointSelectionKernel.SelectRoundRobinIndex(
                ref _cursors[slot * Stride], context.Count, context.ExcludedMask);
        }
    }

    private sealed record Result(int Round, string Phase, int Concurrency, string Policy,
        int Calls, long ElapsedTicks, long P99Ticks, long AllocatedBytes, double Qps, double P99Us,
        double BytesPerCall, int[] Nodes, int[] Connections, double NodeMaxOverMean,
        double ConnectionMaxOverMean, int PeakOutstanding, int[] CursorIncrements, Guid[] Sessions);

    private static async Task<Result> SampleAsync(Fixture fixture, Phase phase, int concurrency,
        int operations, int round, Policy policy, CursorSelector? cursor)
    {
        var rpc = fixture.Proxy.Service;
        var calls = concurrency * operations;
        var latency = new long[calls];
        var counts = new int[concurrency][];
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var workers = new Task[concurrency];
        var starts = new long[calls];
        var ends = new long[calls];
        for (var i = 0; i < concurrency; i++)
        {
            counts[i] = new int[NodeCount * Width];
            workers[i] = WorkerAsync(i);
        }
        var all = Task.WhenAll(workers);
        var cursors = cursor?.Snapshot() ?? [];
        var bytes = GC.GetTotalAllocatedBytes(precise: true);
        var begin = Stopwatch.GetTimestamp();
        start.SetResult();
        await all.WaitAsync(TimeSpan.FromSeconds(90));
        var ticks = Stopwatch.GetTimestamp() - begin;
        bytes = GC.GetTotalAllocatedBytes(precise: true) - bytes;

        await fixture.RequireDrainedAsync();
        if (cursor is not null)
        {
            var after = cursor.Snapshot();
            for (var i = 0; i < after.Length; i++)
                cursors[i] = after[i] - cursors[i];
            if (cursors.Sum() != calls)
                throw new InvalidOperationException("Expected exactly one cursor increment per RPC.");
        }
        var connections = new int[NodeCount * Width];
        foreach (var worker in counts)
            for (var i = 0; i < connections.Length; i++)
                connections[i] += worker[i];
        var nodes = Enumerable.Range(0, NodeCount).Select(i => connections[i * Width] + connections[i * Width + 1]).ToArray();
        int ready = phase == Phase.Removed ? NodeCount - 1 : NodeCount;
        if (nodes.Sum() != calls || (phase == Phase.Removed) != (nodes[0] == 0))
            throw new InvalidOperationException("Unexpected completion or removed endpoint.");
        if (phase != Phase.Slow && connections.Skip(phase == Phase.Removed ? Width : 0).Contains(0))
            throw new InvalidOperationException("A prepared physical connection was never used.");
        if ((policy is Policy.RoundRobin or Policy.SharedCursor) &&
            nodes.Max() - nodes.Skip(phase == Phase.Removed ? 1 : 0).Min() > 1)
            throw new InvalidOperationException("Shared round robin failed to balance calls.");

        Array.Sort(latency);
        var p99 = latency[(calls * 99 + 99) / 100 - 1];
        Array.Sort(starts);
        Array.Sort(ends);
        int peak = 0, completed = 0;
        for (var i = 0; i < calls; i++)
        {
            while (completed < calls && ends[completed] <= starts[i])
                completed++;
            peak = Math.Max(peak, i + 1 - completed);
        }
        return new(round, phase.ToString(), concurrency, policy.ToString(), calls, ticks, p99, bytes,
            calls * (double)Stopwatch.Frequency / ticks, p99 * 1e6 / Stopwatch.Frequency, (double)bytes / calls,
            nodes, connections, nodes.Max() * (double)ready / calls,
            connections.Max() * (double)(ready * Width) / calls, peak, cursors, fixture.Sessions);

        async Task WorkerAsync(int worker)
        {
            var histogram = counts[worker];
            var offset = worker * operations;
            await start.Task;
            for (var i = 0; i < operations; i++)
            {
                var key = (offset + i) * 16;
                var before = starts[offset + i] = Stopwatch.GetTimestamp();
                var response = await rpc.AddAsync(key, 16);
                var end = ends[offset + i] = Stopwatch.GetTimestamp();
                latency[offset + i] = end - before;
                var tag = response - key - 16;
                var slot = tag & ~SlowBit;
                if ((uint)slot >= histogram.Length || (phase == Phase.Removed && slot < Width) ||
                    ((tag & SlowBit) != 0) != (phase == Phase.Slow && slot < Width))
                    throw new InvalidOperationException("Invalid response key or ineligible connection.");
                histogram[slot]++;
            }
        }
    }
}
