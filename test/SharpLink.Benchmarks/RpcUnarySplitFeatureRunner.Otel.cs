using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;

namespace SharpLink.Benchmarks;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal readonly record struct OTelCounts(
    [property: JsonRequired] long Started,
    [property: JsonRequired] long Completed,
    [property: JsonRequired] long FailedUnavailable,
    [property: JsonRequired] long Active,
    [property: JsonRequired] long DurationOk,
    [property: JsonRequired] long DurationUnavailable,
    [property: JsonRequired] long Attempts,
    [property: JsonRequired] long Retries)
{
    internal OTelCounts Since(OTelCounts b) => new(
        Started - b.Started, Completed - b.Completed, FailedUnavailable - b.FailedUnavailable,
        Active - b.Active, DurationOk - b.DurationOk, DurationUnavailable - b.DurationUnavailable,
        Attempts - b.Attempts, Retries - b.Retries);

    internal void Check(int n, bool server)
    {
        var expected = server ? new OTelCounts(2 * n, n, n, 0, n, n, 0, 0)
                              : new OTelCounts(n, n, 0, 0, n, 0, 2 * n, n);
        if (this != expected)
            throw new InvalidOperationException("OTel cumulative counts or business deltas disagree.");
    }
}

internal static partial class RpcUnarySplitFeatureRunner
{
    private const string OtelMode = "otel-evidence";

    // Only one observer owns a process. The SDK is not an extra listener
    // on top of RpcAllocationMeterWitness, and net active != +/- event counts.
    private readonly struct LocalObserver : IDisposable
    {
        private readonly RpcAllocationMeterWitness? _meter;
#if SHARPLINK_OTEL_EVIDENCE
        private readonly RpcSplitOtelLocal? _sdk;
#endif

        internal LocalObserver(Cell cell, bool server)
        {
#if SHARPLINK_OTEL_EVIDENCE
            if (cell.Otel)
            {
                _sdk = new RpcSplitOtelLocal(server);
                return;
            }
#endif
            _meter = cell.OpenMeter();
        }

        internal bool IsValidMode()
        {
#if SHARPLINK_OTEL_EVIDENCE
            if (_sdk is not null)
                return _sdk.IsValidMode();
#endif
            return _meter!.IsValidMode();
        }

        internal Reading Capture()
        {
#if SHARPLINK_OTEL_EVIDENCE
            if (_sdk is not null)
                return new(null, _sdk.Capture());
#endif
            return new(_meter!.Capture(), null);
        }

        public void Dispose()
        {
#if SHARPLINK_OTEL_EVIDENCE
            _sdk?.Dispose();
#endif
            _meter?.Dispose();
        }

#if SHARPLINK_OTEL_EVIDENCE
        internal SdkProof Proof(Reading window) => new(
            RpcSplitOtelLocal.SdkVersion, _sdk!.VerifiedExports, window.Sdk!.Value);
#endif
    }

    private readonly record struct Reading(RpcMeterReceipt? Listener, OTelCounts? Sdk)
    {
        internal Reading Since(Reading before) => Listener is { } current
            ? new(current.Since(before.Listener!.Value), null)
            : new(null, Sdk!.Value.Since(before.Sdk!.Value));

        internal void Check(Cell cell, int count, bool server)
        {
            if (cell.Otel)
                Sdk!.Value.Check(count, server);
            else
                cell.CheckMeter(Listener!.Value, count, server);
        }
    }

#if SHARPLINK_OTEL_EVIDENCE
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record SdkProof(string Version, int ManualCollectionsAndExports, OTelCounts Business);

    private static async Task WriteSdkProofAsync(string path, Cell cell, Result remote,
        int clientHits, SdkProof client, SdkProof server)
    {
        if (!cell.Otel || !cell.Recovered || cell.Timed || cell.Resource || cell.CaptureScopes.HasValue ||
            cell.Warmup != 2 || cell.Count != 4 || remote.Server is not null ||
            client.ManualCollectionsAndExports != 3 || server.ManualCollectionsAndExports != 3 ||
            string.IsNullOrWhiteSpace(client.Version) || server.Version != client.Version)
            throw new InvalidOperationException("Unexpected SDK-only endpoint or manual collection count.");
        client.Business.Check(cell.Count, false);
        server.Business.Check(cell.Count, true);
        await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await JsonSerializer.SerializeAsync(file, new
        {
            schemaVersion = 1,
            mode = OtelMode,
            warmupOperations = cell.Warmup,
            logicalCompleted = cell.Count,
            remote.VerifiedKeys,
            remote.Attempts,
            remote.Unavailable,
            clientTypedHits = clientHits,
            serverTypedHits = remote.Hits,
            client,
            server,
            originalSessionDrainedAndReused = true
        }, JsonOptions).ConfigureAwait(false);
    }
#endif
}
