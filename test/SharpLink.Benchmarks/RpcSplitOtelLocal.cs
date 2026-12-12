#if SHARPLINK_OTEL_EVIDENCE
using System;
using System.Linq;
using System.Reflection;
using System.Threading;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using SharpLink.Abstractions;
using SharpLink.Runtime;

namespace SharpLink.Benchmarks;

// Isolated SDK-only, one provider and one reader per process. No timer or OTLP.
internal sealed class RpcSplitOtelLocal : IDisposable
{
    private readonly bool _server;
    private readonly LocalCheckingExporter _exporter;
    private readonly BaseExportingMetricReader _reader;
    private readonly MeterProvider _provider;
    private int _calls;
    internal static string SdkVersion => typeof(MeterProvider).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? throw new InvalidOperationException("Missing OpenTelemetry SDK build identity.");

    private static bool ExpectedMode(bool enabled) =>
        !SharpLinkTelemetry.ClientActivitySource.HasListeners() && !SharpLinkTelemetry.ServerActivitySource.HasListeners() &&
        SharpLinkTelemetry.ClientCallsEnabled == enabled && SharpLinkTelemetry.ServerCallsEnabled == enabled;

    internal RpcSplitOtelLocal(bool server)
    {
        if (!ExpectedMode(false) || !SharpLinkAssemblyManifestLoader.TryLoad(
                typeof(IRpcUnaryFeatureProbe).Assembly, out var manifest).Succeeded)
            throw new InvalidOperationException("Expected clean method and SDK-only mode.");
        var contract = manifest!.Contracts.Single(c => c.ContractType == typeof(IRpcUnaryFeatureProbe));
        var method = contract.Methods.Single(m => m.Name == nameof(IRpcUnaryFeatureProbe.RetryAsync));
        _server = server;
        _exporter = new LocalCheckingExporter(server, contract.ContractId, method.MethodId);
        _reader = new BaseExportingMetricReader(_exporter)
        {
            TemporalityPreference = MetricReaderTemporalityPreference.Cumulative
        };
        _provider = OpenTelemetry.Sdk.CreateMeterProviderBuilder().SetResourceBuilder(ResourceBuilder.CreateEmpty())
            .AddMeter(SharpLinkTelemetry.Meter.Name).AddReader(_reader).Build();
        if (!ExpectedMode(true) || _exporter.Sequence != 0)
        {
            _provider.Dispose();
            throw new InvalidOperationException("OTel service did not activate.");
        }
    }

    internal bool IsValidMode() => ExpectedMode(true) && _calls == _exporter.Sequence;
    internal OTelCounts Capture()
    {
        var total = _calls switch
        {
            0 => 2, // warmup
            1 => 6, // four more logical successes
            2 => 7, // reuse
            _ => throw new InvalidOperationException("Unexpected manual collection.")
        };
        if (!IsValidMode() || !_reader.Collect(10_000) || ++_calls != _exporter.Sequence)
            throw new InvalidOperationException("Manual collect or export failed.");
        var snapshot = _exporter.Latest;
        snapshot.Check(total, _server);
        return snapshot;
    }

    internal int VerifiedExports => _calls == 3 && IsValidMode() ? _calls :
        throw new InvalidOperationException("Incomplete producer/collect/export sequence.");

    // Shutdown can cause further exports; those are not manual checkpoints.
    public void Dispose() => _provider.Dispose();

    private sealed class LocalCheckingExporter(bool server, long contract, long method) : BaseExporter<Metric>
    {
        private int _sequence;
        internal int Sequence => Volatile.Read(ref _sequence);
        internal OTelCounts Latest { get; private set; }

        public override ExportResult Export(in Batch<Metric> batch)
        {
            long started = 0, completed = 0, failed = 0, active = 0, ok = 0, unavailable = 0, attempts = 0, retries = 0;
            int mask = 0;
            foreach (var metric in batch)
            {
                if (metric.Name is not ("sharplink.calls.started" or "sharplink.calls.completed" or
                    "sharplink.calls.failed" or "sharplink.calls.duration" or "sharplink.calls.active" or
                    "sharplink.client.attempts" or "sharplink.client.retries" or "sharplink.calls.abandoned" or
                    "sharplink.resource_exhausted" or "sharplink.responses.late_dropped"))
                    continue;
                foreach (ref readonly var point in metric.GetMetricPoints())
                {
                    int count = 0;
                    string? side = null, status = null;
                    long? ci = null, mi = null;
                    foreach (var tag in point.Tags)
                    {
                        count++;
                        switch (tag.Key)
                        {
                            case "rpc.side": side = tag.Value as string; break;
                            case "rpc.sharplink.status": status = tag.Value as string; break;
                            case "rpc.sharplink.contract_id": ci = tag.Value is long c ? c : null; break;
                            case "rpc.sharplink.method_id": mi = tag.Value is long m ? m : null; break;
                            default: return ExportResult.Failure;
                        }
                    }
                    bool plain = metric.Name is "sharplink.client.attempts" or "sharplink.client.retries";
                    bool classified = metric.Name is "sharplink.calls.failed" or "sharplink.calls.duration";
                    if (plain ? server || count != 0 :
                        side != (server ? "server" : "client") || ci != contract || mi != method ||
                        count != (classified ? 4 : 3) || (classified ? status is not ("Ok" or "Unavailable") : status != null))
                        return ExportResult.Failure;
                    int flag;
                    switch (metric.Name)
                    {
                        case "sharplink.calls.started": flag = 1; started = point.GetSumLong(); break;
                        case "sharplink.calls.completed": flag = 2; completed = point.GetSumLong(); break;
                        case "sharplink.calls.active": flag = 4; active = point.GetSumLong(); break;
                        case "sharplink.calls.duration" when status == "Ok": flag = 8; ok = point.GetHistogramCount(); break;
                        case "sharplink.calls.duration" when status == "Unavailable": flag = 16; unavailable = point.GetHistogramCount(); break;
                        case "sharplink.calls.failed" when status == "Unavailable": flag = 32; failed = point.GetSumLong(); break;
                        case "sharplink.client.attempts": flag = 64; attempts = point.GetSumLong(); break;
                        case "sharplink.client.retries": flag = 128; retries = point.GetSumLong(); break;
                        default: return ExportResult.Failure;
                    }
                    if ((mask & flag) != 0)
                        return ExportResult.Failure;
                    mask |= flag;
                }
            }
            // Require each expected point exactly once, including a real zero active sum.
            const int shared = 1 | 2 | 4 | 8;
            if (mask != (server ? shared | 16 | 32 : shared | 64 | 128))
                return ExportResult.Failure;
            Latest = new(started, completed, failed, active, ok, unavailable, attempts, retries);
            Interlocked.Increment(ref _sequence);
            return ExportResult.Success;
        }
    }
}
#endif
