using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Runtime.InteropServices;
using System.Text.Json;
using SharpLink.Abstractions;

internal static class Program
{
    private static readonly RpcMethodDescriptor Method = new(0x12345678, 0x76543210, RpcMethodKind.Unary,
        HasResponsePayload: true, HasClientStreams: false, HasMethodTimeout: false, MethodTimeout: null);
#if CANDIDATE
    private static readonly RpcMetricIdentity Identity = new(Method);
#endif
    private static readonly object ContractTag = Method.ContractId;
    private static readonly object MethodTag = Method.MethodId;
    private static int _measurements;

    private static void Record()
    {
#if CANDIDATE
        var client = SharpLinkTelemetry.StartClientCall(Method, Identity);
        client.Complete();
        var server = SharpLinkTelemetry.StartServerCall(Method, 1, Identity);
#else
        var client = SharpLinkTelemetry.StartClientCall(Method);
        client.Complete();
        var server = SharpLinkTelemetry.StartServerCall(Method, 1);
#endif
        server.Complete();
    }

    private static void Main(string[] args)
    {
        var mode = args[0];
        var version = args[1];
        if (SharpLinkTelemetry.ClientActivitySource.HasListeners() || SharpLinkTelemetry.ServerActivitySource.HasListeners())
            throw new InvalidOperationException("Tracing must be off");
        using var rawMeter = new Meter("MeterIdentityProbe");
        var rawCounter = rawMeter.CreateCounter<long>("counter");
        var rawDelta = rawMeter.CreateUpDownCounter<long>("delta");
        var rawHistogram = rawMeter.CreateHistogram<double>("histogram");
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, owner) =>
        {
            if (mode.StartsWith("raw-", StringComparison.Ordinal))
            {
                if (ReferenceEquals(instrument.Meter, rawMeter))
                    owner.EnableMeasurementEvents(instrument);
                return;
            }
            if (!ReferenceEquals(instrument.Meter, SharpLinkTelemetry.Meter))
                return;
            var name = instrument.Name;
            if (mode == "all" && name.StartsWith("sharplink.calls.", StringComparison.Ordinal)
                || mode == "counter" && name is "sharplink.calls.started" or "sharplink.calls.completed" or "sharplink.calls.active"
                || mode == "histogram" && name == "sharplink.calls.duration")
                owner.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>(static (_, _, _, _) => _measurements++);
        listener.SetMeasurementEventCallback<double>(static (_, _, _, _) => _measurements++);
        listener.Start();
        Action operation = mode switch
        {
            "raw-counter-taglist" => () =>
            {
                var tags = new TagList { { "rpc.side", "client" }, { "rpc.sharplink.contract_id", ContractTag }, { "rpc.sharplink.method_id", MethodTag } };
                rawCounter.Add(1, tags);
            },
            "raw-delta-fixed" => () => rawDelta.Add(1, new KeyValuePair<string, object?>("rpc.side", "client"),
                new KeyValuePair<string, object?>("rpc.sharplink.contract_id", ContractTag),
                new KeyValuePair<string, object?>("rpc.sharplink.method_id", MethodTag)),
            "raw-histogram-taglist" => () =>
            {
                var tags = new TagList { { "rpc.side", "client" }, { "rpc.sharplink.contract_id", ContractTag }, { "rpc.sharplink.method_id", MethodTag }, { "rpc.sharplink.status", "Ok" } };
                rawHistogram.Record(1, tags);
            },
            "raw-box" => () => { GC.KeepAlive((object)Method.ContractId); GC.KeepAlive((object)Method.MethodId); },
            "off" or "counter" or "histogram" or "all" => Record,
            _ => throw new ArgumentException(mode)
        };
        int expected = mode switch { "off" or "raw-box" => 0, "counter" => 8, "histogram" => 2, "all" => 10, _ => 1 };
        const int warmup = 300_000;
        const int count = 2_000_000;
        for (int i = 0; i < warmup; i++) operation();
        for (int sample = 0; sample < 5; sample++)
        {
            _measurements = 0;
            int g0 = GC.CollectionCount(0), g1 = GC.CollectionCount(1), g2 = GC.CollectionCount(2);
            long before = GC.GetAllocatedBytesForCurrentThread();
            long start = Stopwatch.GetTimestamp();
            for (int i = 0; i < count; i++) operation();
            long end = Stopwatch.GetTimestamp();
            long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            if (_measurements != expected * count)
                throw new InvalidOperationException($"Expected {expected * count} measurements, got {_measurements}");
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                version, mode, sample, operations = count, bytes, bytesPerOp = (double)bytes / count,
                elapsedTicks = end - start, frequency = Stopwatch.Frequency,
                nsPerOp = (end - start) * (1e9 / Stopwatch.Frequency) / count,
                measurements = _measurements, gen0 = GC.CollectionCount(0) - g0,
                gen1 = GC.CollectionCount(1) - g1, gen2 = GC.CollectionCount(2) - g2,
                runtime = RuntimeInformation.FrameworkDescription, architecture = RuntimeInformation.ProcessArchitecture.ToString()
            }));
        }
    }
}
