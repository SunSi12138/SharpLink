using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using SharpLink.Abstractions;
using SharpLink.Runtime;

namespace SharpLink.Benchmarks;

// Standalone process: preallocate all exceptions, expected tag names and callbacks.
// The identical probe can measure the stock and candidate trees without requiring the
// stock allocation assertions to pass.
internal static class MeterTagAllocationProbe
{
    private static readonly RpcMethodDescriptor Method = new(0x12345678, 0x76543210, RpcMethodKind.Unary,
        HasResponsePayload: true, HasClientStreams: false, HasMethodTimeout: false, MethodTimeout: null);
    private static readonly RpcMetricIdentity Identity = new(Method);

    internal static void Run(bool requireZero = true, int repetitions = 3, int rounds = 16_384)
    {
        Require(!SharpLinkTelemetry.ClientActivitySource.HasListeners() &&
            !SharpLinkTelemetry.ServerActivitySource.HasListeners() &&
            !SharpLinkTelemetry.ClientCallsEnabled && !SharpLinkTelemetry.ServerCallsEnabled,
            "standalone probe requires no call observers");

        var codes = Enum.GetValues<SharpLinkErrorCode>();
        var capacities = new List<int>();
        for (var power = 0; power < 31; power++)
        {
            var capacity = 1 << power;
            try
            {
                new SharedMemoryTransportOptions { CapacityPerDirectionBytes = capacity }.Validate();
                capacities.Add(capacity);
            }
            catch (ArgumentOutOfRangeException)
            {
            }
        }
        var supported = capacities.ToArray();
        Require(supported.Length > 0, "validated capacity census");

        var failures = new List<Exception>();
        var failureNames = new List<string>();
        foreach (var code in codes)
        {
            Require(SharpLinkTelemetry.GetMetricStatusName(code) == code.ToString(), $"status {code}");
            if (code == SharpLinkErrorCode.Unknown)
                continue;
            failures.Add(new SharpLinkException(code, "preallocated probe failure"));
            failureNames.Add(code.ToString());
        }
        failures.Add(new OperationCanceledException("preallocated cancellation"));
        failureNames.Add(nameof(SharpLinkErrorCode.Cancelled));
        failures.Add(new InvalidOperationException("preallocated failure"));
        failureNames.Add(nameof(SharpLinkErrorCode.Internal));

        foreach (var value in new[] { int.MinValue, -1, 22, int.MaxValue })
        {
            var code = (SharpLinkErrorCode)value;
            Require(SharpLinkTelemetry.GetMetricStatusName(code) == code.ToString(),
                $"undefined or future code {value} retains its legacy status");
        }

        Measure("known-status", rounds * codes.Length, repetitions, requireZero, () =>
        {
            for (var round = 0; round < rounds; round++)
                foreach (var code in codes)
                    GC.KeepAlive(SharpLinkTelemetry.GetMetricStatusName(code));
        });

        void RecordCapacities()
        {
            for (var round = 0; round < rounds; round++)
                foreach (var capacity in supported)
                    SharpLinkTelemetry.RecordSharedMemoryConnection("client", capacity);
        }

        Measure("capacity-off", rounds * supported.Length, repetitions, requireZero, RecordCapacities);
        Measure("unsupported-capacity-off", rounds, repetitions, requireZero, () =>
        {
            for (var i = 0; i < rounds; i++)
                SharpLinkTelemetry.RecordSharedMemoryConnection("server", -12345);
        });
        Measure("attempt-failure-off", rounds * failures.Count, repetitions, requireZero, () =>
        {
            for (var round = 0; round < rounds; round++)
                foreach (var failure in failures)
                {
                    var attempt = SharpLinkTelemetry.StartClientAttempt(Method, 1);
                    attempt.Complete(failure);
                }
        });

        // Listener attachment happens after the disabled measurements. Verify both the numeric
        // type/value and reference reuse for every real transport capacity.
        var boxes = new object?[supported.Length];
        var capacityCount = 0;
        var valid = true;
        var reused = true;
        using (var listener = new MeterListener())
        {
            listener.InstrumentPublished = static (instrument, owner) =>
            {
                if (ReferenceEquals(instrument.Meter, SharpLinkTelemetry.Meter) &&
                    instrument.Name == "sharplink.shared_memory.connections")
                    owner.EnableMeasurementEvents(instrument);
            };
            listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
            {
                object? boxed = null;
                string? side = null;
                string? backend = null;
                foreach (var tag in tags)
                {
                    if (tag.Key == "sharplink.shared_memory.capacity")
                        boxed = tag.Value;
                    else if (tag.Key == "rpc.side")
                        side = tag.Value as string;
                    else if (tag.Key == "sharplink.shared_memory.notification_backend")
                        backend = tag.Value as string;
                }

                capacityCount++;
                valid &= value == 1 && backend == "named-pipe-control";
                if (boxed is not int capacity)
                {
                    valid = false;
                    return;
                }

                if (capacity == -12345)
                {
                    valid &= side == "server";
                    return;
                }

                var index = Array.BinarySearch(supported, capacity);
                valid &= index >= 0 && side is "client" or "server";
                if (index < 0)
                    return;
                if (boxes[index] is { } previous)
                    reused &= ReferenceEquals(previous, boxed);
                else
                    boxes[index] = boxed;
            });
            listener.Start();

            // The first pass populates reference expectations before any allocation window.
            foreach (var capacity in supported)
            {
                SharpLinkTelemetry.RecordSharedMemoryConnection("client", capacity);
                SharpLinkTelemetry.RecordSharedMemoryConnection("server", capacity);
            }
            Require(valid && capacityCount == supported.Length * 2, "capacity tag schema");

            Measure("capacity-on", rounds * supported.Length, repetitions, requireZero, RecordCapacities,
                () => capacityCount = 0, () => valid && capacityCount == rounds * supported.Length &&
                    (!requireZero || reused));

            Measure("unsupported-capacity-on", rounds, repetitions, requireZero: false, () =>
            {
                for (var i = 0; i < rounds; i++)
                    SharpLinkTelemetry.RecordSharedMemoryConnection("server", -12345);
            }, () => capacityCount = 0, () => valid && capacityCount == rounds);
        }

        // Failure and duration use the same public status labels. Callback validation
        // deliberately does not throw (observer isolation would swallow assertions).
        var expected = string.Empty;
        var failedCount = 0;
        var durationCount = 0;
        valid = true;
        using (var listener = new MeterListener())
        {
            listener.InstrumentPublished = static (instrument, owner) =>
            {
                if (ReferenceEquals(instrument.Meter, SharpLinkTelemetry.Meter) &&
                    instrument.Name is "sharplink.calls.failed" or "sharplink.calls.duration")
                    owner.EnableMeasurementEvents(instrument);
            };
            void Observe(ReadOnlySpan<KeyValuePair<string, object?>> tags)
            {
                string? status = null;
                foreach (var tag in tags)
                    if (tag.Key == "rpc.sharplink.status")
                        status = tag.Value as string;
                valid &= status == expected;
            }
            listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
            {
                valid &= value == 1;
                Observe(tags);
                failedCount++;
            });
            listener.SetMeasurementEventCallback<double>((_, value, tags, _) =>
            {
                valid &= value >= 0;
                Observe(tags);
                durationCount++;
            });
            listener.Start();

            Measure("failed-call-meter", rounds * failures.Count, repetitions, requireZero, () =>
            {
                for (var round = 0; round < rounds; round++)
                    for (var i = 0; i < failures.Count; i++)
                    {
                        expected = failureNames[i];
                        var scope = SharpLinkTelemetry.StartClientCall(Method, Identity);
                        scope.Complete(failures[i]);
                    }
            }, () => { failedCount = 0; durationCount = 0; },
                () => valid && failedCount == rounds * failures.Count && durationCount == failedCount);
        }

        // Trace compatibility only: Activity creation itself is not a zero-allocation claim.
        var stopped = 0;
        var traceValid = true;
        var source = SharpLinkTelemetry.ClientActivitySource;
        using (var listener = new ActivityListener
        {
            ShouldListenTo = candidate => ReferenceEquals(candidate, source),
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            SampleUsingParentId = static (ref ActivityCreationOptions<string> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                stopped++;
                traceValid &= activity.Status == ActivityStatusCode.Error &&
                    activity.StatusDescription == expected &&
                    activity.GetTagItem("error.type") is string;
            }
        })
        {
            ActivitySource.AddActivityListener(listener);
            for (var i = 0; i < failures.Count; i++)
            {
                expected = failureNames[i];
                var call = SharpLinkTelemetry.StartClientCall(Method, Identity);
                call.Complete(failures[i]);
                var attempt = SharpLinkTelemetry.StartClientAttempt(Method, 1);
                attempt.Complete(failures[i]);
            }
        }
        Require(traceValid && stopped == failures.Count * 2, "logical and attempt Activity status compatibility");
        Require(!SharpLinkTelemetry.ClientActivitySource.HasListeners(),
            "probe did not leave a trace listener registered");
    }

    private static void Measure(string mode, int operations, int repetitions, bool requireZero,
        Action run, Action? reset = null, Func<bool>? validate = null)
    {
        reset?.Invoke();
        run();
        Require(validate?.Invoke() ?? true, $"warm-up measurements: {mode}");

        for (var sample = 0; sample < repetitions; sample++)
        {
            reset?.Invoke();
            var before = GC.GetAllocatedBytesForCurrentThread();
            var start = Stopwatch.GetTimestamp();
            run();
            var elapsed = Stopwatch.GetElapsedTime(start);
            var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            Require(validate?.Invoke() ?? true, $"measurement count or schema: {mode}");
            Console.WriteLine(FormattableString.Invariant(
                $"[MeterTags] mode={mode} sample={sample} operations={operations} bytes={bytes} bytesPerOp={(double)bytes / operations:F6} nsPerOp={elapsed.TotalNanoseconds / operations:F3}"));
            Require(!requireZero || bytes == 0, $"{mode} allocated {bytes} bytes");
        }
    }

    private static void Require(bool condition, string detail)
    {
        if (!condition)
            throw new InvalidOperationException($"Meter tag probe: {detail}");
    }
}
