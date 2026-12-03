using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using SharpLink.Abstractions;

namespace SharpLink.Benchmarks;

// Isolate production CallScope emission, SDK aggregation, and collection/export. No RPC,
// payload, user callbacks, network or OTLP serializer is included in these measurements.
internal static class OtelMeterEvidenceRunner
{
    private const int Samples = 5;
    private const int PairsPerSample = 131_072;
    private const long Contract = 0x12345678;
    private const long FirstMethod = 0x76540000;
    private static readonly string[] CallInstruments =
    [
        "sharplink.calls.started", "sharplink.calls.completed",
        "sharplink.calls.active", "sharplink.calls.duration"
    ];

    internal static void Run(string[] args)
    {
#if !SHARPLINK_RELEASE_BUILD
        throw new InvalidOperationException("OTel evidence requires a Release build.");
#else
        if (Environment.Version.Major != 10 || !RuntimeFeature.IsDynamicCodeCompiled ||
            args.Length != 2 || args[0] is not ("off" or "listener" or "full" or "rollup" or "periodic") ||
            !int.TryParse(args[1], out var cardinality) || cardinality is not (32 or 256))
            throw new ArgumentException("Usage: --otel-meter-evidence off|listener|full|rollup|periodic 32|256 (.NET 10 JIT)");

        var mode = args[0];
        Require(!SharpLinkTelemetry.ClientCallsEnabled && !SharpLinkTelemetry.ServerCallsEnabled,
            "fresh standalone process without call observers");
        var cases = new MethodCase[cardinality];
        for (var i = 0; i < cases.Length; i++)
        {
            var descriptor = new RpcMethodDescriptor(Contract, FirstMethod + i, RpcMethodKind.Unary,
                HasResponsePayload: true, HasClientStreams: false, HasMethodTimeout: false, MethodTimeout: null);
            cases[i] = new(descriptor, new RpcMetricIdentity(descriptor));
        }
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            kind = "environment",
            mode,
            cardinality,
            runtime = Environment.Version.ToString(),
            sdk = typeof(MeterProvider).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
            pairsPerSample = PairsPerSample,
            samples = Samples
        }));

        if (mode is "off" or "listener")
            RunListener(mode, cases);
        else if (mode == "periodic")
            RunPeriodic(cases);
        else
            RunAggregation(mode, cases);
#endif
    }

    private static void RunListener(string mode, MethodCase[] cases)
    {
        var enabled = mode == "listener";
        long measurements = 0;
        var meter = SharpLinkTelemetry.Meter;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, owner) =>
        {
            if (enabled && ReferenceEquals(instrument.Meter, meter))
                owner.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, _, _, _) => measurements++);
        listener.SetMeasurementEventCallback<double>((_, _, _, _) => measurements++);
        listener.Start();
        RequireMode(enabled);
        Record(cases, PairsPerSample);
        for (var sample = 0; sample < Samples; sample++)
        {
            measurements = 0;
            var row = MeasureRecord(cases, PairsPerSample);
            Require(measurements == (enabled ? 10L * PairsPerSample : 0L), "listener exact measurement count");
            WriteRecord(mode, cases.Length, sample, row, measurements);
        }
    }

    private static void RunAggregation(string mode, MethodCase[] cases)
    {
        var rollup = mode == "rollup";
        var exporter = new CheckingExporter(cases.Length, rollup);
        // No timer, exporter, observable polling or collection inside producer windows.
        var reader = new BaseExportingMetricReader(exporter)
        {
            TemporalityPreference = MetricReaderTemporalityPreference.Cumulative
        };
        using var provider = CreateProvider(reader, rollup);
        RequireMode(true);

        long pairs = cases.Length;
        var cold = MeasureRecord(cases, cases.Length);
        WriteRecord(mode + "-first-series", cases.Length, -1, cold, null);
        Collect(reader, exporter, pairs, mode + "-first-series", cases.Length, -1);

        // Warm all tag combinations before the steady-state windows. Each collection uses
        // cumulative temporality so totals can be verified independently of the window count.
        Record(cases, PairsPerSample);
        pairs += PairsPerSample;
        Collect(reader, exporter, pairs, mode + "-warmup", cases.Length, -1);
        for (var sample = 0; sample < Samples; sample++)
        {
            var row = MeasureRecord(cases, PairsPerSample);
            pairs += PairsPerSample;
            WriteRecord(mode, cases.Length, sample, row, null);
            Collect(reader, exporter, pairs, mode, cases.Length, sample);
        }
    }

    private static MeterProvider CreateProvider(MetricReader reader, bool rollup)
    {
        var builder = OpenTelemetry.Sdk.CreateMeterProviderBuilder().AddMeter(SharpLinkTelemetry.Meter.Name);
        if (rollup)
        {
            // Explicit deployment tradeoff, never a SharpLink default: retain side/status
            // totals, drop contract/method attribution from these four call metric streams.
            foreach (var instrument in CallInstruments)
            {
                builder.AddView(instrument, new MetricStreamConfiguration
                {
                    TagKeys = ["rpc.side", "rpc.sharplink.status"],
                    CardinalityLimit = 32
                });
            }
        }
        return builder.AddReader(reader).Build();
    }

    private static void Collect(MetricReader reader, CheckingExporter exporter, long pairs,
        string mode, int cardinality, int sample)
    {
        var before = GC.GetAllocatedBytesForCurrentThread();
        var allBefore = GC.GetTotalAllocatedBytes(precise: true);
        var start = Stopwatch.GetTimestamp();
        var collected = reader.Collect(10_000);
        var elapsed = Stopwatch.GetElapsedTime(start);
        var threadBytes = GC.GetAllocatedBytesForCurrentThread() - before;
        var processBytes = GC.GetTotalAllocatedBytes(precise: true) - allBefore;
        Require(collected, "SDK manual collection");
        var receipt = exporter.Snapshot;
        Verify(receipt, pairs, cardinality, exporter.Rollup);
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            kind = "collect",
            mode,
            cardinality,
            sample,
            pairs,
            threadBytes,
            processBytes,
            ns = elapsed.TotalNanoseconds,
            receipt
        }));
    }

    private static void RunPeriodic(MethodCase[] cases)
    {
        // Deliberately hold one real periodic SDK export. A dedicated producer must
        // complete independently while that exporter remains blocked. This is an
        // isolation test, not a representative OTLP network performance benchmark.
        using var blocker = new ExportBlocker();
        var exporter = new CheckingExporter(cases.Length, rollup: false, blocker);
        var reader = new PeriodicExportingMetricReader(exporter, 1000, 10_000)
        {
            TemporalityPreference = MetricReaderTemporalityPreference.Cumulative
        };
        using var provider = CreateProvider(reader, rollup: false);
        RequireMode(true);
        Record(cases, PairsPerSample);
        // A periodic collection may overlap warm-up. Wait for a complete warm-up
        // receipt rather than accepting a ForceFlush that joined an older collection.
        var warmup = WaitForPeriodicWarmup(exporter, blocker, cases.Length);

        using var finished = new ManualResetEventSlim();
        RecordSample sample = default;
        Exception? producerError = null;
        var producer = new Thread(() =>
        {
            try { sample = MeasureRecord(cases, PairsPerSample); }
            catch (Exception error) { producerError = error; }
            finally { finished.Set(); }
        })
        { IsBackground = true, Name = "SharpLink-OTel-producer" };

        bool completedWhileBlocked;
        long blockedProcessBytes;
        var producerStarted = false;
        ExportObservation blocked = default;
        blocker.Arm();
        try
        {
            Require(blocker.Entered.Wait(TimeSpan.FromSeconds(10)), "periodic exporter did not enter");
            blocked = blocker.Blocked;
            Require(blocked.Sequence > warmup.Sequence, "blocked export must be a new collection");
            Verify(blocked.Receipt, PairsPerSample, cases.Length, rollup: false);
            var before = GC.GetTotalAllocatedBytes(precise: true);
            producer.Start();
            producerStarted = true;
            completedWhileBlocked = finished.Wait(TimeSpan.FromSeconds(5));
            blockedProcessBytes = GC.GetTotalAllocatedBytes(precise: true) - before;
            Require(!blocker.Released.IsSet && !blocker.HoldTimedOut,
                "export was released or timed out before producer receipt");
        }
        finally
        {
            // Release the SDK exporter even when a regression prevents producer progress.
            blocker.Released.Set();
            if (producerStarted && !producer.Join(TimeSpan.FromSeconds(10)))
                throw new InvalidOperationException("producer failed to exit after releasing exporter");
        }
        Require(producerError is null, $"producer error: {producerError}");
        Require(completedWhileBlocked, "slow exporter blocked producer");
        Require(blocker.ExportThread != sample.ThreadId, "exporter must run on another thread");
        Require(!blocker.HoldTimedOut, "blocked export timed out");
        // OTel 1.21 MetricReader.Collect can fold concurrent requests into an in-flight
        // collection. Releasing the exporter does not mean that collection has retired.
        // Do not use ForceFlush as a freshness barrier. The first subsequent completed
        // periodic batch must include every measurement from both producer phases.
        var final = WaitForCompletedExport(exporter, blocker, blocked.Sequence, Stopwatch.GetTimestamp());
        Verify(final.Receipt, 2L * PairsPerSample, cases.Length, rollup: false);
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            kind = "isolation",
            mode = "periodic",
            cardinality = cases.Length,
            producerThread = sample.ThreadId,
            exporterThread = blocker.ExportThread,
            producerCompletedWhileExporterBlocked = completedWhileBlocked,
            producerBytes = sample.ThreadBytes,
            blockedProcessBytes,
            pairs = PairsPerSample,
            producerNs = sample.Nanoseconds,
            warmupSequence = warmup.Sequence,
            blockedSequence = blocked.Sequence,
            finalSequence = final.Sequence,
            blockedReceipt = blocked.Receipt,
            receipt = final.Receipt
        }));
    }

    private static ExportObservation WaitForPeriodicWarmup(CheckingExporter exporter, ExportBlocker blocker, int cardinality)
    {
        var started = Stopwatch.GetTimestamp();
        var sequence = 0L;
        while (true)
        {
            var observed = WaitForCompletedExport(exporter, blocker, sequence, started);
            var receipt = observed.Receipt;
            // Only warm-up can legitimately be observed mid-recording. Never accept an
            // overshoot or invalid tag, and use one shared deadline for all partial batches.
            Require(receipt.Started <= 2L * PairsPerSample && receipt.Completed <= 2L * PairsPerSample &&
                receipt.DurationCount <= 2L * PairsPerSample && receipt.InvalidPoints == 0,
                $"invalid warm-up periodic receipt: {receipt}");
            if (receipt.Started == 2L * PairsPerSample && receipt.Completed == 2L * PairsPerSample &&
                receipt.DurationCount == 2L * PairsPerSample)
            {
                Verify(receipt, PairsPerSample, cardinality, rollup: false);
                return observed;
            }
            sequence = observed.Sequence;
        }
    }

    private static ExportObservation WaitForCompletedExport(CheckingExporter exporter, ExportBlocker blocker,
        long previousSequence, long started)
    {
        var timeout = TimeSpan.FromSeconds(10);
        while (true)
        {
            var observation = exporter.Observation;
            if (observation.Sequence > previousSequence)
                return observation;

            var remaining = timeout - Stopwatch.GetElapsedTime(started);
            if (remaining <= TimeSpan.Zero || !blocker.CompletedExport.WaitOne(remaining))
                throw new TimeoutException($"No completed periodic export after sequence {previousSequence}; last={observation}");
        }
    }

    private static void RequireMode(bool enabled)
    {
        Require(SharpLinkTelemetry.ClientCallsEnabled == enabled && SharpLinkTelemetry.ServerCallsEnabled == enabled &&
            !SharpLinkTelemetry.ClientActivitySource.HasListeners() && !SharpLinkTelemetry.ServerActivitySource.HasListeners(),
            "selected Meter mode with tracing disabled");
    }

    private static RecordSample MeasureRecord(MethodCase[] cases, int pairs)
    {
        var threadBefore = GC.GetAllocatedBytesForCurrentThread();
        var processBefore = GC.GetTotalAllocatedBytes(precise: true);
        var start = Stopwatch.GetTimestamp();
        Record(cases, pairs);
        var elapsed = Stopwatch.GetElapsedTime(start);
        var threadBytes = GC.GetAllocatedBytesForCurrentThread() - threadBefore;
        var processBytes = GC.GetTotalAllocatedBytes(precise: true) - processBefore;
        return new(pairs, threadBytes, processBytes, elapsed.TotalNanoseconds, Environment.CurrentManagedThreadId);
    }

    private static void Record(MethodCase[] cases, int pairs)
    {
        for (var i = 0; i < pairs; i++)
        {
            ref readonly var method = ref cases[i & (cases.Length - 1)];
            var client = SharpLinkTelemetry.StartClientCall(method.Descriptor, method.Identity);
            client.Complete();
            var server = SharpLinkTelemetry.StartServerCall(method.Descriptor, 1, method.Identity);
            server.Complete();
        }
    }

    private static void WriteRecord(string mode, int cardinality, int sample, RecordSample row, long? measurements)
    {
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            kind = "record",
            mode,
            cardinality,
            sample,
            pairs = row.Pairs,
            threadBytes = row.ThreadBytes,
            processBytes = row.ProcessBytes,
            threadBytesPerPair = (double)row.ThreadBytes / row.Pairs,
            processBytesPerPair = (double)row.ProcessBytes / row.Pairs,
            nsPerPair = row.Nanoseconds / row.Pairs,
            measurements
        }));
    }

    private static void Verify(ExportReceipt receipt, long pairs, int cardinality, bool rollup)
    {
        var seriesPerInstrument = 2 * (rollup ? 1 : cardinality);
        Require(receipt.Started == 2 * pairs && receipt.Completed == 2 * pairs && receipt.DurationCount == 2 * pairs &&
            receipt.Active == 0 && receipt.StartedPoints == seriesPerInstrument &&
            receipt.CompletedPoints == seriesPerInstrument && receipt.ActivePoints == seriesPerInstrument &&
            receipt.DurationPoints == seriesPerInstrument && receipt.InvalidPoints == 0,
            $"export count, cardinality, or tag mismatch: {receipt}; pairs={pairs}, cardinality={cardinality}, rollup={rollup}");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException($"OTel Meter evidence: {message}");
    }

    private readonly record struct MethodCase(RpcMethodDescriptor Descriptor, RpcMetricIdentity Identity);
    private readonly record struct RecordSample(int Pairs, long ThreadBytes, long ProcessBytes, double Nanoseconds, int ThreadId);

    private readonly record struct ExportReceipt(long Started, long Completed, long Active, long DurationCount,
        int StartedPoints, int CompletedPoints, int ActivePoints, int DurationPoints, int InvalidPoints);

    private readonly record struct ExportObservation(long Sequence, ExportReceipt Receipt);

    // Inspect SDK-owned Metric/MetricPoint values during Export only. Do not retain them,
    // since the reader may reuse their storage on the next collection.
    private sealed class CheckingExporter(int cardinality, bool rollup, ExportBlocker? blocker = null) : BaseExporter<Metric>
    {
        private readonly Lock _gate = new();
        private long _sequence;
        private ExportObservation _snapshot;
        internal bool Rollup => rollup;
        internal ExportReceipt Snapshot => Observation.Receipt;
        internal ExportObservation Observation
        {
            get { lock (_gate) return _snapshot; }
        }

        public override ExportResult Export(in Batch<Metric> batch)
        {
            long started = 0, completed = 0, active = 0, duration = 0;
            int startedPoints = 0, completedPoints = 0, activePoints = 0, durationPoints = 0, invalid = 0;
            foreach (var metric in batch)
            {
                if (metric.Name is not ("sharplink.calls.started" or "sharplink.calls.completed" or
                    "sharplink.calls.active" or "sharplink.calls.duration"))
                    continue;
                foreach (ref readonly var point in metric.GetMetricPoints())
                {
                    if (!ValidTags(in point, metric.Name == "sharplink.calls.duration"))
                        invalid++;
                    switch (metric.Name)
                    {
                        case "sharplink.calls.started":
                            started += point.GetSumLong();
                            startedPoints++;
                            break;
                        case "sharplink.calls.completed":
                            completed += point.GetSumLong();
                            completedPoints++;
                            break;
                        case "sharplink.calls.active":
                            active += point.GetSumLong();
                            activePoints++;
                            break;
                        case "sharplink.calls.duration":
                            duration += point.GetHistogramCount();
                            durationPoints++;
                            break;
                    }
                }
            }
            var receipt = new ExportReceipt(started, completed, active, duration,
                startedPoints, completedPoints, activePoints, durationPoints, invalid);
            var observation = new ExportObservation(Interlocked.Increment(ref _sequence), receipt);
            blocker?.HoldOnce(observation);
            // Publish only after a blocked callback has actually been released. Its
            // receipt describes the old snapshot and cannot satisfy a newer sequence.
            lock (_gate)
                _snapshot = observation;
            blocker?.CompletedExport.Set();
            return ExportResult.Success;
        }

        private bool ValidTags(in MetricPoint point, bool duration)
        {
            string? side = null;
            string? status = null;
            long? contract = null;
            long? method = null;
            var count = 0;
            foreach (var tag in point.Tags)
            {
                count++;
                switch (tag.Key)
                {
                    case "rpc.side": side = tag.Value as string; break;
                    case "rpc.sharplink.status": status = tag.Value as string; break;
                    case "rpc.sharplink.contract_id": contract = tag.Value is long c ? c : null; break;
                    case "rpc.sharplink.method_id": method = tag.Value is long m ? m : null; break;
                }
            }
            return side is "client" or "server" &&
                (duration ? status == "Ok" : status is null) &&
                (rollup
                    ? count == (duration ? 2 : 1) && contract is null && method is null
                    : count == (duration ? 4 : 3) && contract == Contract &&
                        method >= FirstMethod && method < FirstMethod + cardinality);
        }
    }

    private sealed class ExportBlocker : IDisposable
    {
        private int _armed;
        private int _holdTimedOut;
        internal readonly ManualResetEventSlim Entered = new();
        internal readonly ManualResetEventSlim Released = new();
        internal readonly AutoResetEvent CompletedExport = new(false);
        internal int ExportThread { get; private set; }
        internal ExportObservation Blocked { get; private set; }
        internal bool HoldTimedOut => Volatile.Read(ref _holdTimedOut) != 0;

        internal void Arm() => Volatile.Write(ref _armed, 1);

        internal void HoldOnce(ExportObservation observation)
        {
            if (Interlocked.Exchange(ref _armed, 0) != 1)
                return;
            ExportThread = Environment.CurrentManagedThreadId;
            Blocked = observation;
            Entered.Set();
            if (!Released.Wait(TimeSpan.FromSeconds(15)))
            {
                Volatile.Write(ref _holdTimedOut, 1);
                throw new TimeoutException("The periodic exporter was not explicitly released.");
            }
        }

        public void Dispose()
        {
            Entered.Dispose();
            Released.Dispose();
            CompletedExport.Dispose();
        }
    }
}
