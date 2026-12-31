using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Text.Json;
using SharpLink.Abstractions;
using SharpLink.Sdk;

namespace SharpLink.TelemetryProbe;

[RpcContract]
public interface IMeasure : IService
{
    ValueTask<int> Echo(int value, CancellationToken token);
}

[RpcService]
public sealed class Measure : IMeasure
{
    public ValueTask<int> Echo(int value, CancellationToken token) => ValueTask.FromResult(value);
}

// This is a single-version diagnostic, separate from the paired performance gate.
// Every mode uses the same process and validated calls, with a fresh prepared session per row.
internal static class Program
{
    private const int Workers = 8;
    private const int Measured = 8192;
    private const int Warmup = 1024;

    private static async Task Main(string[] args)
    {
        if (args.Length != 1) throw new ArgumentException("Specify the JSON output path.");
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = deadline.Token;
        var rows = new List<object>();

        for (int round = 0; round < 5; ++round)
        {
            for (int position = 0; position < 3; ++position)
            {
                var mode = (round + position) % 3;
                await MeasureAsync(round, position, mode);
            }
        }

        var result = new
        {
            commit = Environment.GetEnvironmentVariable("GITHUB_SHA"),
            runtime = Environment.Version.ToString(),
            cores = Environment.ProcessorCount,
            serverGc = System.Runtime.GCSettings.IsServerGC,
            transport = "TCP loopback",
            workers = Workers,
            warmupPerRow = Warmup,
            countsIncludeWarmup = true,
            rows
        };
        await File.WriteAllTextAsync(args[0], JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }), ct);

        async Task MeasureAsync(int round, int position, int mode)
        {
            // Drain the previous pair before installing a listener for the next
            // row. An outstanding response can precede its final lease return.
            await using var server = SharpLinkNode.CreateBuilder().ListenTcp("server", IPAddress.Loopback, 0)
                .AllowAnonymous("server").Build();
            await using var registration = await server.CreateServiceAsync<IMeasure>(new Measure(), Expose.On("server"), ct);
            await server.StartAsync(ct);
            var port = ((IPEndPoint)server.GetLocalEndPoint("server")!).Port;
            await using var client = SharpLinkNode.CreateBuilder().DialTcp("client", "127.0.0.1", port)
                .AllowAnonymous("client").Build();
            await client.StartAsync(ct);
            var peer = await client.OpenSessionAsync("client", ct);
            var proxy = peer.CreateProxy<IMeasure>();
            await proxy.PrepareAsync(TimeSpan.FromSeconds(10), ct);
            using var counters = new Listeners(mode);
            await ExerciseAsync(Warmup);
            await counters.DrainAsync(Warmup, ct);
            var startBytes = GC.GetTotalAllocatedBytes(true);
            var start = Stopwatch.GetTimestamp();
            await ExerciseAsync(Measured);
            var elapsed = Stopwatch.GetElapsedTime(start);
            var bytes = GC.GetTotalAllocatedBytes(true) - startBytes;
            await counters.DrainAsync(Warmup + Measured, ct);
            rows.Add(new
            {
                round = round + 1,
                position = position + 1,
                mode = new[] { "disabled", "meter", "meter-and-all-activities" }[mode],
                validated = Measured,
                elapsedSeconds = elapsed.TotalSeconds,
                throughput = Measured / elapsed.TotalSeconds,
                allocatedBytes = bytes,
                allocatedBytesPerCall = (double)bytes / Measured,
                counters.Calls,
                counters.Attempts,
                counters.Activities,
                counters.Acquired,
                counters.Returned,
                counters.Active
            });

            Task ExerciseAsync(int count) => Task.WhenAll(Enumerable.Range(0, Workers).Select(async worker =>
            {
                for (int i = worker; i < count; i += Workers)
                    if (await proxy.Service.Echo(i, ct) != i) throw new InvalidOperationException("Echo validation failed.");
            }));
        }

    }

    private sealed class Listeners : IDisposable
    {
        private readonly int _mode;
        private readonly MeterListener? _meter;
        private readonly ActivityListener? _activities;
        private long _calls, _attempts, _spans, _acquired, _returned;
        internal long Calls => Interlocked.Read(ref _calls);
        internal long Attempts => Interlocked.Read(ref _attempts);
        internal long Activities => Interlocked.Read(ref _spans);
        internal long Acquired => Interlocked.Read(ref _acquired);
        internal long Returned => Interlocked.Read(ref _returned);
        internal long Active => Acquired - Returned;

        internal Listeners(int mode)
        {
            _mode = mode;
            if (mode == 0) return;
            _meter = new MeterListener
            {
                InstrumentPublished = static (instrument, owner) =>
                {
                    if (instrument.Meter.Name == "SharpLink" && instrument.Name.StartsWith("rpc.", StringComparison.Ordinal))
                        owner.EnableMeasurementEvents(instrument);
                }
            };
            _meter.SetMeasurementEventCallback<long>((instrument, value, _, _) =>
            {
                switch (instrument.Name)
                {
                    case "rpc.calls": Interlocked.Add(ref _calls, value); break;
                    case "rpc.attempts": Interlocked.Add(ref _attempts, value); break;
                    case "rpc.active.leases" when value == 1: Interlocked.Increment(ref _acquired); break;
                    case "rpc.active.leases" when value == -1: Interlocked.Increment(ref _returned); break;
                }
            });
            _meter.SetMeasurementEventCallback<double>(static (_, _, _, _) => { });
            _meter.Start();
            if (mode != 2) return;
            _activities = new ActivityListener
            {
                ShouldListenTo = static source => ReferenceEquals(source, NodeTelemetry.ActivitySource),
                Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = activity =>
                {
                    if (activity.OperationName is "rpc.call" or "rpc.attempt") Interlocked.Increment(ref _spans);
                }
            };
            ActivitySource.AddActivityListener(_activities);
        }

        internal async Task DrainAsync(int n, CancellationToken ct)
        {
            long expectedCalls = _mode == 0 ? 0 : 2L * n;
            long expectedAttempts = _mode == 0 ? 0 : n;
            long expectedSpans = _mode == 2 ? 3L * n : 0;
            var start = Stopwatch.GetTimestamp();
            while (Calls != expectedCalls || Attempts != expectedAttempts || Acquired != expectedAttempts ||
                Returned != expectedAttempts || Activities != expectedSpans)
            {
                if (Stopwatch.GetElapsedTime(start) > TimeSpan.FromSeconds(5))
                    throw new InvalidOperationException($"Observer counts differ in mode {_mode}, calls={Calls}, attempts={Attempts}, spans={Activities}, leases=+{Acquired}/-{Returned}.");
                await Task.Delay(1, ct);
            }
        }

        public void Dispose()
        {
            _activities?.Dispose();
            _meter?.Dispose();
        }
    }
}
