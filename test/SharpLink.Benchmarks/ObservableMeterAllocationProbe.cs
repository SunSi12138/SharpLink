using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using SharpLink.Abstractions;

namespace SharpLink.Benchmarks;

// Exercise the public MeterListener polling path rather than invoking a private
// callback in isolation. Exact values, tags and counts accompany every byte window.
internal static class ObservableMeterAllocationProbe
{
    private const int Rounds = 8192;
    private static readonly string[] Names =
    [
        "sharplink.client.endpoints.active",
        "sharplink.client.endpoints.ready",
        "sharplink.client.endpoints.draining",
        "sharplink.client.connections.active",
        "sharplink.client.connections.retiring"
    ];
    private static readonly int[] Offsets = [3, 5, 7, 11, 13];

    internal sealed record PollSample(string Case, int Index, int Polls, int ThreadId, long Bytes,
        double NanosecondsPerPoll, long StartTimestamp, long EndTimestamp);

    internal static void RunEvidence(string[] args)
    {
#if !SHARPLINK_RELEASE_BUILD
        throw new InvalidOperationException("Observable Meter evidence requires Release.");
#else
        if (Environment.Version.Major != 10 || !RuntimeFeature.IsDynamicCodeCompiled ||
            args.Length != 1 || args[0] is not ("baseline" or "candidate"))
            throw new ArgumentException("Usage: --observable-meter-evidence baseline|candidate (.NET 10 JIT)");

        Console.WriteLine($"[ObservableMeter] mode={args[0]} runtime={Environment.Version} tiered=" +
            $"{Environment.GetEnvironmentVariable("DOTNET_TieredCompilation") ?? "default"}");
        Run(new List<PollSample>());
#endif
    }

    internal static void Run(List<PollSample> samples)
    {
        Require(!SharpLinkTelemetry.ClientCallsEnabled && !SharpLinkTelemetry.ServerCallsEnabled,
            "no pre-existing call observers");

        long[] baseline;
        using (var witness = new Witness())
            baseline = witness.Capture();

        // Mutate before subscribing. Observable up/down counters must expose the
        // existing total to a late subscriber, not only subsequent deltas.
        ChangeCounters(1);
        var expected = WithOffsets(baseline, 1);
        try
        {
            using var first = new Witness();
            using var second = new Witness();
            first.Expect(expected);
            second.Expect(expected);
            PollAndVerify(first);
            PollAndVerify(second);

            ChangeCounters(1);
            try
            {
                first.Expect(WithOffsets(baseline, 2));
                second.Expect(WithOffsets(baseline, 2));
                PollAndVerify(first);
                PollAndVerify(second);
            }
            finally
            {
                ChangeCounters(-1);
                first.Expect(expected);
                second.Expect(expected);
            }
            PollAndVerify(first);

            // An exception from one measurement callback must not break later polls.
            var failure = new InvalidOperationException("observable callback probe");
            first.OnActive = () => throw failure;
            first.Reset();
            var threw = false;
            try
            {
                first.Poll();
            }
            catch (AggregateException error)
            {
                threw = error.InnerExceptions.Count == 1 && ReferenceEquals(error.InnerExceptions[0], failure);
            }
            finally
            {
                first.OnActive = null;
            }
            Require(threw, "observable listener exception must propagate through MeterListener");
            first.Verify(1);
            PollAndVerify(first);

            MeasureWindows("single", first, null, samples);
            first.Reset();
            var positive = Measure(first, 128, inject: true);
            first.Verify(128);
            var rejected = !IsZeroAllocation(positive.Bytes);
            Console.WriteLine($"[ObservableMeter] positiveControlBytes={positive.Bytes} rejected={rejected}");
            Require(positive.Bytes >= 128L * 128 && rejected, "injected allocation must fail the exact zero predicate");

            // Reenter from inside the first instrument's measurement callback. Change
            // its value for the inner poll, and restore it before the outer poll resumes.
            var nestedExpected = (long[])expected.Clone();
            nestedExpected[0]++;
            second.Expect(nestedExpected);
            first.OnActive = () =>
            {
                SharpLinkTelemetry.AddClientActiveEndpoints(1);
                try
                {
                    second.Poll();
                }
                finally
                {
                    SharpLinkTelemetry.AddClientActiveEndpoints(-1);
                }
            };
            try
            {
                MeasureWindows("nested", first, second, samples);
            }
            finally
            {
                first.OnActive = null;
                second.Expect(expected);
            }
            PollAndVerify(first);
            PollAndVerify(second);

            MeasureConcurrent(first, second, samples);
        }
        finally
        {
            ChangeCounters(-1);
        }

        using (var final = new Witness())
        {
            final.Expect(baseline);
            PollAndVerify(final);
        }

        Require(samples.Count == 12, "all single/nested/concurrent windows must be retained");
        var zero = samples.All(static sample => IsZeroAllocation(sample.Bytes));
        Console.WriteLine($"[ObservableMeter] {(zero ? "ZERO" : "NONZERO")} instruments=5 windows={samples.Count} " +
            $"rawBytes=[{string.Join(", ", samples.Select(static sample => sample.Bytes))}]");
        Require(zero, "every observed polling window must be exactly zero");
    }

    private static void MeasureWindows(string name, Witness witness, Witness? nested, List<PollSample> samples,
        Barrier? windowStart = null, Action? firstPoll = null)
    {
        // Fixed predeclared warm-up includes the exact loop, callback, counter read
        // and runtime polling path; it is not extended in response to failures.
        witness.Reset();
        nested?.Reset();
        SynchronizeWindow(windowStart);
        if (firstPoll is not null)
            witness.OnActive = firstPoll;
        _ = Measure(witness, Rounds, inject: false);
        witness.Verify(Rounds);
        nested?.Verify(Rounds);
        for (var i = 0; i < 3; i++)
        {
            witness.Reset();
            nested?.Reset();
            SynchronizeWindow(windowStart);
            if (firstPoll is not null)
                witness.OnActive = firstPoll;
            var measurement = Measure(witness, Rounds, inject: false);
            samples.Add(new(name, i, Rounds, Environment.CurrentManagedThreadId, measurement.Bytes,
                measurement.Nanoseconds / Rounds, measurement.StartTimestamp, measurement.EndTimestamp));
            Console.WriteLine(FormattableString.Invariant(
                $"[ObservableMeter] case={name} sample={i} polls={Rounds} thread={Environment.CurrentManagedThreadId} bytes={measurement.Bytes} nsPerPoll={measurement.Nanoseconds / Rounds:F3} start={measurement.StartTimestamp} end={measurement.EndTimestamp}"));
            witness.Verify(Rounds);
            nested?.Verify(Rounds);
        }
    }

    private static void MeasureConcurrent(Witness first, Witness second, List<PollSample> samples)
    {
        using var overlap = new Barrier(2);
        using var windowStart = new Barrier(2);
        var measuredOverlap = new PollRendezvous();
        var results = new[] { new List<PollSample>(3), new List<PollSample>(3) };
        var errors = new Exception?[2];
        var witnesses = new[] { first, second };
        var threads = new Thread[2];
        for (var i = 0; i < threads.Length; i++)
        {
            var slot = i;
            threads[i] = new Thread(() =>
            {
                try
                {
                    var witness = witnesses[slot];
                    // Both listeners must be inside a callback for the same instrument
                    // at once. The barrier is only used in this functional receipt.
                    witness.OnActive = () =>
                    {
                        Require(overlap.SignalAndWait(TimeSpan.FromSeconds(10)), "concurrent callback overlap");
                    };
                    try
                    {
                        PollAndVerify(witness);
                    }
                    finally
                    {
                        witness.OnActive = null;
                    }
                    // Preallocate the delegate before the measured windows. The
                    // first real callback in each window rendezvous with its peer
                    // inside the allocation interval, then unhooks itself.
                    // Subsequent polls take the original uninstrumented path.
                    Action firstPoll = () =>
                    {
                        witness.OnActive = null;
                        measuredOverlap.ArriveAndWait();
                    };
                    try
                    {
                        MeasureWindows(slot == 0 ? "parallel-a" : "parallel-b",
                            witness, null, results[slot], windowStart, firstPoll);
                    }
                    finally
                    {
                        witness.OnActive = null;
                    }
                }
                catch (Exception error)
                {
                    errors[slot] = error;
                }
            })
            { IsBackground = true, Name = "SharpLink-Observable-Meter" };
        }

        foreach (var thread in threads)
            thread.Start();
        foreach (var thread in threads)
            if (!thread.Join(TimeSpan.FromSeconds(30)))
                throw new TimeoutException("Concurrent Observable Meter worker failed to exit.");

        foreach (var result in results)
            samples.AddRange(result);
        foreach (var error in errors)
            if (error is not null)
                throw new InvalidOperationException("Concurrent Observable Meter receipt failed.", error);

        // The paired timestamp intervals must actually overlap. A common start
        // barrier alone cannot establish this if one worker is descheduled.
        // This proves window overlap, not overlap of every individual callback.
        Require(measuredOverlap.Arrivals == 8, "both actual poll callbacks rendezvous in each warm/measured window");
        Require(results[0].Count == 3 && results[1].Count == 3, "complete parallel sample sets");
        for (var i = 0; i < 3; i++)
        {
            var a = results[0][i];
            var b = results[1][i];
            Require(a.Index == i && b.Index == i && a.ThreadId != b.ThreadId &&
                Math.Max(a.StartTimestamp, b.StartTimestamp) < Math.Min(a.EndTimestamp, b.EndTimestamp),
                $"parallel sample {i} did not overlap: a=[{a.StartTimestamp}, {a.EndTimestamp}], b=[{b.StartTimestamp}, {b.EndTimestamp}]");
        }
    }

    // One pair of arrivals for the fixed warmup and for each measured window.
    // No event, barrier, task, or delegate allocation in the timed/byte interval.
    // The outer start barrier separates phases; the monotonically increasing
    // ticket prevents a fast peer from resetting a flag under a slow peer.
    private sealed class PollRendezvous
    {
        private int _arrivals;

        internal int Arrivals => Volatile.Read(ref _arrivals);

        internal void ArriveAndWait()
        {
            var ticket = Interlocked.Increment(ref _arrivals);
            var pair = (ticket + 1) & ~1;
            var start = Stopwatch.GetTimestamp();
            while (Volatile.Read(ref _arrivals) < pair)
            {
                if (Stopwatch.GetElapsedTime(start) >= TimeSpan.FromSeconds(10))
                    throw new TimeoutException("Concurrent Observable Meter poll callback did not arrive.");
                Thread.Yield();
            }
        }
    }

    private static void SynchronizeWindow(Barrier? windowStart)
    {
        if (windowStart is not null)
            Require(windowStart.SignalAndWait(TimeSpan.FromSeconds(10)), "parallel window start");
    }

    private static bool IsZeroAllocation(long bytes) => bytes == 0;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (long Bytes, double Nanoseconds, long StartTimestamp, long EndTimestamp) Measure(
        Witness witness, int rounds, bool inject)
    {
        var before = GC.GetAllocatedBytesForCurrentThread();
        var start = Stopwatch.GetTimestamp();
        PollLoop(witness, rounds, inject);
        var end = Stopwatch.GetTimestamp();
        var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        return (bytes, Stopwatch.GetElapsedTime(start, end).TotalNanoseconds, start, end);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void PollLoop(Witness witness, int rounds, bool inject)
    {
        for (var i = 0; i < rounds; i++)
        {
            witness.Poll();
            if (inject)
                GC.KeepAlive(new byte[128]);
        }
    }

    private static void PollAndVerify(Witness witness)
    {
        witness.Reset();
        witness.Poll();
        witness.Verify(1);
    }

    private static long[] WithOffsets(long[] baseline, int multiple)
    {
        var values = new long[Names.Length];
        for (var i = 0; i < values.Length; i++)
            values[i] = baseline[i] + Offsets[i] * multiple;
        return values;
    }

    private static void ChangeCounters(int direction)
    {
        SharpLinkTelemetry.AddClientActiveEndpoints(3L * direction);
        SharpLinkTelemetry.AddClientReadyEndpoints(5L * direction);
        SharpLinkTelemetry.AddClientDrainingEndpoints(7L * direction);
        SharpLinkTelemetry.AddClientRetiringConnections(13L * direction);
        for (var i = 0; i < 11; i++)
        {
            if (direction > 0)
                SharpLinkTelemetry.ConnectionOpened("client");
            else
                SharpLinkTelemetry.ConnectionClosed("client");
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException($"Observable Meter: {message}");
    }

    private sealed class Witness : IDisposable
    {
        private readonly MeterListener _listener = new();
        private readonly bool[] _seen = new bool[Names.Length];
        private readonly int[] _counts = new int[Names.Length];
        private readonly long[] _last = new long[Names.Length];
        private long[]? _expected;
        private int _invalid;
        private bool _badPublication;
        internal Action? OnActive;

        internal Witness()
        {
            var meter = SharpLinkTelemetry.Meter;
            _listener.InstrumentPublished = (instrument, owner) =>
            {
                if (!ReferenceEquals(instrument.Meter, meter) || !instrument.IsObservable)
                    return;
                var index = Array.IndexOf(Names, instrument.Name);
                if (index < 0 || _seen[index] || instrument is not ObservableUpDownCounter<long> ||
                    instrument.Unit != (index < 3 ? "{endpoint}" : "{connection}"))
                {
                    _badPublication = true;
                    return;
                }

                _seen[index] = true;
                owner.EnableMeasurementEvents(instrument, index);
            };
            _listener.SetMeasurementEventCallback<long>(OnMeasurement);
            _listener.Start();
            if (_badPublication || !_seen.All(static seen => seen))
            {
                _listener.Dispose();
                throw new InvalidOperationException("Observable Meter instrument census/type/unit mismatch.");
            }
        }

        internal long[] Capture()
        {
            _expected = null;
            PollAndVerify(this);
            return (long[])_last.Clone();
        }

        internal void Expect(long[] values) => _expected = values;

        internal void Poll() => _listener.RecordObservableInstruments();

        internal void Reset()
        {
            Array.Clear(_counts);
            _invalid = 0;
        }

        internal void Verify(int rounds)
        {
            Require(_invalid == 0, "unexpected observable measurement value or tags");
            for (var i = 0; i < Names.Length; i++)
                Require(_counts[i] == rounds, $"{Names[i]}: expected {rounds}, observed {_counts[i]}");
        }

        private void OnMeasurement(Instrument instrument, long value, ReadOnlySpan<KeyValuePair<string, object?>> tags, object? state)
        {
            var index = (int)state!;
            _counts[index]++;
            _last[index] = value;
            if (!tags.IsEmpty || (_expected is not null && _expected[index] != value))
                _invalid++;
            if (index == 0)
                OnActive?.Invoke();
        }

        public void Dispose() => _listener.Dispose();
    }
}
