using System;
using System.Diagnostics.Metrics;
using SharpLink.Abstractions;

namespace SharpLink.Benchmarks;

// Run from the standalone allocation-gate self-test, not the process-wide
// test host. A no-op listener must still see every real measurement.
internal static class MeterIdentityAllocationProbe
{
    private static readonly RpcMethodDescriptor Method = new(0x12345678, 0x76543210, RpcMethodKind.Unary,
        HasResponsePayload: true, HasClientStreams: false, HasMethodTimeout: false, MethodTimeout: null);
    private static readonly RpcMetricIdentity Identity = new(Method);
    private static int _measurements;

    internal static void Run()
    {
        if (SharpLinkTelemetry.ClientActivitySource.HasListeners() || SharpLinkTelemetry.ServerActivitySource.HasListeners())
            throw new InvalidOperationException("Metric allocation gate requires tracing to be disabled.");
        if (SharpLinkTelemetry.ServerCallsEnabled)
            throw new InvalidOperationException("Rejection lookup requires call metrics and tracing to be disabled before the probe.");

        MeterTagAllocationProbe.Run();

        using var listener = new MeterListener();
        listener.InstrumentPublished = static (instrument, owner) =>
        {
            if (ReferenceEquals(instrument.Meter, SharpLinkTelemetry.Meter) &&
                instrument.Name is "sharplink.calls.started" or "sharplink.calls.completed" or
                    "sharplink.calls.active" or "sharplink.calls.duration")
                owner.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>(static (_, _, _, _) => _measurements++);
        listener.SetMeasurementEventCallback<double>(static (_, _, _, _) => _measurements++);
        listener.Start();
        if (!SharpLinkTelemetry.ServerCallsEnabled)
            throw new InvalidOperationException("Server rejection lookup must be enabled for a Meter-only observer.");

        // Warm both branches. Descriptor-only calls preserve the original lazy
        // boxing path and serve as a positive control using the same instruments.
        const int warmup = 50_000;
        for (var i = 0; i < warmup; i++)
        {
            Record(Identity);
            Record(null);
        }

        const int count = 16_384;
        for (var sample = 0; sample < 3; sample++)
        {
            var uncached = Measure(null, count);
            var cached = Measure(Identity, count);
            Console.WriteLine($"[MeterIdentity] sample={sample} operations={count} cachedBytes={cached} uncachedBytes={uncached}");
            if (cached != 0 || uncached <= 0)
                throw new InvalidOperationException($"Metric identity allocation gate failed: cached={cached}, uncached={uncached}.");
        }
    }

    private static long Measure(RpcMetricIdentity? identity, int count)
    {
        _measurements = 0;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < count; i++)
            Record(identity);
        var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        if (_measurements != count * 10)
            throw new InvalidOperationException($"Metric identity gate observed {_measurements} instead of {count * 10} measurements.");
        return bytes;
    }

    private static void Record(RpcMetricIdentity? identity)
    {
        var client = SharpLinkTelemetry.StartClientCall(Method, identity);
        client.Complete();
        var server = SharpLinkTelemetry.StartServerCall(Method, 1, identity);
        server.Complete();
    }
}
