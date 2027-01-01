using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Reflection;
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
        var instruments = DiscoverInstruments();
        if (args[0] == "--test-observer-guard")
        {
            TestObserverGuard(instruments);
            return;
        }
        var commit = Revision(typeof(Program).Assembly);
        var serverCommit = Revision(typeof(SharpLinkNode).Assembly);
        if (commit != serverCommit || Environment.GetEnvironmentVariable("GITHUB_SHA") is { } sha && commit != sha)
            throw new InvalidOperationException("Telemetry probe, node and checkout revisions differ.");
        var startedMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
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
            commit,
            serverCommit,
            run = Environment.GetEnvironmentVariable("GITHUB_RUN_ID"),
            attempt = Environment.GetEnvironmentVariable("GITHUB_RUN_ATTEMPT"),
            startedMs,
            completedMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            instruments = instruments.Select(i => i.Name).ToArray(),
            frequency = Stopwatch.Frequency,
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
            var before = CheckObservers(instruments, 0);
            ObserverState warmup, measured, drained;
            object warmupCounters;
            long startBytes, endBytes, startTimestamp, endTimestamp;
            int warmupValidated, validated;
            var counters = new Listeners(mode);
            using (counters)
            {
                warmup = CheckObservers(instruments, mode);
                warmupValidated = await ExerciseAsync(Warmup);
                await counters.DrainAsync(Warmup, ct);
                warmupCounters = new { counters.Calls, counters.Attempts, counters.Activities,
                    counters.Acquired, counters.Returned, counters.Active };
                measured = CheckObservers(instruments, mode);
                startBytes = GC.GetTotalAllocatedBytes(true);
                startTimestamp = Stopwatch.GetTimestamp();
                validated = await ExerciseAsync(Measured);
                endTimestamp = Stopwatch.GetTimestamp();
                endBytes = GC.GetTotalAllocatedBytes(true);
                await counters.DrainAsync(Warmup + Measured, ct);
                drained = CheckObservers(instruments, mode);
            }
            var after = CheckObservers(instruments, 0);
            var elapsed = Stopwatch.GetElapsedTime(startTimestamp, endTimestamp);
            var bytes = endBytes - startBytes;
            rows.Add(new
            {
                round = round + 1,
                position = position + 1,
                mode = new[] { "disabled", "meter", "meter-and-all-activities" }[mode],
                observers = new { before, warmup, measured, drained, after },
                warmupCounters,
                warmupValidated,
                validated,
                startTimestamp,
                endTimestamp,
                startBytes,
                endBytes,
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

            async Task<int> ExerciseAsync(int count)
            {
                var completed = await Task.WhenAll(Enumerable.Range(0, Workers).Select(async worker =>
                {
                    var verified = 0;
                    for (int i = worker; i < count; i += Workers)
                    {
                        if (await proxy.Service.Echo(i, ct) != i) throw new InvalidOperationException("Echo validation failed.");
                        ++verified;
                    }
                    return verified;
                }));
                var total = completed.Sum();
                if (total != count) throw new InvalidOperationException("Incomplete Echo validation.");
                return total;
            }
        }
    }

    private static string Revision(Assembly assembly)
    {
        var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        var revision = version?.Split('+').Last();
        return revision is { Length: 40 } && revision.All(char.IsAsciiHexDigit)
            ? revision : throw new InvalidOperationException($"Missing source revision on {assembly.FullName}.");
    }

    private readonly record struct ObserverState(int enabledInstruments, bool activityListener);

    private static bool IsNodeInstrument(Instrument instrument) =>
        ReferenceEquals(instrument.Meter, SharpLinkTelemetry.Meter) && instrument.Name.StartsWith("rpc.", StringComparison.Ordinal);

    private static Instrument[] DiscoverInstruments()
    {
        // Force node instrument publication. The temporary listener only enumerates
        // instruments, without enabling any measurements or remaining in a timed row.
        _ = NodeTelemetry.ActivitySource;
        var instruments = new List<Instrument>();
        using (var discovery = new MeterListener())
        {
            discovery.InstrumentPublished = (instrument, _) =>
            {
                if (IsNodeInstrument(instrument)) instruments.Add(instrument);
            };
            discovery.Start();
        }
        if (instruments.Count != 7 || instruments.DistinctBy(i => i.Name).Count() != 7)
            throw new InvalidOperationException("Unexpected node instrument inventory.");
        return instruments.OrderBy(i => i.Name, StringComparer.Ordinal).ToArray();
    }

    private static ObserverState CheckObservers(Instrument[] instruments, int mode)
    {
        var state = new ObserverState(instruments.Count(i => i.Enabled), NodeTelemetry.ActivitySource.HasListeners());
        if (state.enabledInstruments != (mode == 0 ? 0 : instruments.Length) || state.activityListener != (mode == 2))
            throw new InvalidOperationException($"Unexpected process observers in mode {mode}: {state}.");
        return state;
    }

    private static void TestObserverGuard(Instrument[] instruments)
    {
        CheckObservers(instruments, 0);
        using (var meter = new MeterListener())
        {
            meter.InstrumentPublished = (instrument, owner) =>
            {
                if (instrument == instruments[0]) owner.EnableMeasurementEvents(instrument);
            };
            meter.Start();
            ExpectRejection(0);
        }
        CheckObservers(instruments, 0);
        using (var activity = new ActivityListener
        {
            ShouldListenTo = static s => ReferenceEquals(s, NodeTelemetry.ActivitySource),
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded
        })
        {
            ActivitySource.AddActivityListener(activity);
            ExpectRejection(0);
            using var meterOnly = new Listeners(1);
            ExpectRejection(1);
        }
        CheckObservers(instruments, 0);

        void ExpectRejection(int mode)
        {
            try { CheckObservers(instruments, mode); }
            catch (InvalidOperationException) { return; }
            throw new InvalidOperationException($"Ambient observer accepted in mode {mode}.");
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
                    if (IsNodeInstrument(instrument))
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
