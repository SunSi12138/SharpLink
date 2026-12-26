using System;
using System.Collections.Generic;
using System.Diagnostics;
using SharpLink.Abstractions;

namespace SharpLink.Benchmarks;

// Single-threaded attribution controls. Initial tags deliberately change what callbacks see.
// Keep those cases on a private ActivitySource with immutable inputs and no external observers.
internal static class ActivityTagAllocationProbe
{
    internal static void Run()
    {
        using var source = new ActivitySource("SharpLink.Benchmarks.ActivityTags");
        var client = SharpLinkTelemetry.ClientActivitySource;
        if (Activity.Current is not null || source.HasListeners() || SharpLinkTelemetry.ClientCallsEnabled)
            throw new InvalidOperationException("Run the Activity probe in an unobserved standalone process.");

        using var parent = new Activity("parent").SetIdFormat(ActivityIdFormat.W3C).Start();
        var method = new RpcMethodDescriptor(0x100000001, 0x200000002, RpcMethodKind.Unary, true, false, false, null);
        var identity = new RpcMetricIdentity(method);
        KeyValuePair<string, object?>[] tags =
        [
            new("rpc.system", "sharplink"),
            new("rpc.sharplink.contract_id", identity.ContractTag),
            new("rpc.sharplink.method_id", identity.MethodTag),
            new("rpc.sharplink.method_kind", nameof(RpcMethodKind.Unary)),
            new("rpc.sharplink.attempt", 1)
        ];
        const string name = "sharplink.rpc.attempt";
        const ActivityKind kind = ActivityKind.Client;

        Compare(ActivitySamplingResult.PropagationData);
        Compare(ActivitySamplingResult.AllDataAndRecorded);

        void Compare(ActivitySamplingResult decision)
        {
            var full = decision == ActivitySamplingResult.AllDataAndRecorded;
            int samples = 0, initial = 0, starts = 0, early = 0, stops = 0, tagCount = 0, errors = 0;
            var unexpectedSampling = 0;
            using var listener = new ActivityListener
            {
                ShouldListenTo = candidate => ReferenceEquals(candidate, source) || ReferenceEquals(candidate, client),
                Sample = (ref ActivityCreationOptions<ActivityContext> options) =>
                {
                    samples++;
                    if (options.Tags is not null)
                        initial++;
                    return decision;
                },
                ActivityStarted = span =>
                {
                    starts++;
                    // Unlike a shared test host, this process must actually exercise both modes.
                    if (span.IsAllDataRequested != full || span.Recorded != full)
                        unexpectedSampling++;
                    if (span.EnumerateTagObjects().MoveNext())
                        early++;
                },
                ActivityStopped = span =>
                {
                    stops++;
                    if (span.IsAllDataRequested != full || span.Recorded != full)
                        unexpectedSampling++;
                    var entries = span.EnumerateTagObjects();
                    while (entries.MoveNext())
                    {
                        tagCount++;
                        if (entries.Current.Key == "error.type" &&
                            Equals(entries.Current.Value, typeof(SharpLinkException).FullName))
                            errors++;
                    }
                }
            };
            ActivitySource.AddActivityListener(listener);
            var normalTags = full ? tags.Length : 0;

            Measure("create-empty", () => { using var span = Create(); }, 0);
            Measure("create-append", () => { using var span = CreateTagged(); }, normalTags);
            Measure("create-initial", () =>
            {
                using var span = source.CreateActivity(name, kind, default(ActivityContext), tags)!.Start();
            }, tags.Length, upfront: true);
            Measure("start-initial", () =>
            {
                using var span = source.StartActivity(name, kind, default(ActivityContext), tags);
            }, tags.Length, upfront: true);

            Measure("status", () => { using var span = Failed(); }, normalTags);
            Measure("status-error-tag", () => { using var span = Error(); }, normalTags + 1, error: true);
            Measure("status-error-tag-witness", () =>
            {
                using var span = Error();
                if (span.TraceId != parent.TraceId || span.ParentSpanId != parent.SpanId || span.SpanId == default)
                    throw new InvalidOperationException("Unexpected attempt parent.");
            }, normalTags + 1, error: true);
            // Explicit encoding and parsing are controls only. RPC does not send a W3C header.
            Measure("status-error-tag-id", () =>
            {
                using var span = Error();
                GC.KeepAlive(span.Id);
            }, normalTags + 1, error: true);
            Measure("status-error-tag-roundtrip", () =>
            {
                using var span = Error();
                if (!ActivityContext.TryParse(span.Id, null, out _))
                    throw new InvalidOperationException("Invalid W3C ID.");
            }, normalTags + 1, error: true);
            Measure("wire-unavailable", () =>
            {
                var attempt = SharpLinkTelemetry.StartClientAttempt(method, 1, identity);
                attempt.CompleteWireUnavailable();
            }, normalTags + 1, error: true);

            Activity Create() => source.CreateActivity(name, kind)!.Start();

            Activity CreateTagged()
            {
                var span = Create();
                if (span.IsAllDataRequested)
                    foreach (var tag in tags)
                        span.AddTag(tag.Key, tag.Value);
                return span;
            }

            Activity Failed() => CreateTagged().SetStatus(ActivityStatusCode.Error, nameof(SharpLinkErrorCode.Unavailable));
            Activity Error() => Failed().SetTag("error.type", typeof(SharpLinkException).FullName);

            void Measure(string mode, Action run, int expectedTags, bool upfront = false, bool error = false)
            {
                const int count = 16_384;
                for (var sample = -1; sample < 3; sample++)
                {
                    samples = initial = starts = early = stops = tagCount = errors = unexpectedSampling = 0;
                    var before = GC.GetAllocatedBytesForCurrentThread();
                    for (var i = 0; i < count; i++)
                        run();
                    var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
                    if (samples != count || starts != count || stops != count || initial != (upfront ? count : 0) ||
                        early != initial || tagCount != expectedTags * count || errors != (error ? count : 0) ||
                        unexpectedSampling != 0 || !ReferenceEquals(Activity.Current, parent))
                        throw new InvalidOperationException(
                            $"Unexpected {decision}/{mode} callbacks {samples}/{starts}/{stops}, " +
                            $"sampling mismatches={unexpectedSampling}, initial={initial}, early={early}, " +
                            $"tags={tagCount}, errors={errors}.");
                    if (sample >= 0)
                        Console.WriteLine(FormattableString.Invariant(
                            $"[ActivityTags] mode={mode} sampling={decision} sample={sample} samples={samples} initial={initial} starts={starts} early={early} stops={stops} tags={tagCount} errors={errors} bytes={bytes} bytesPerOp={(double)bytes / count:F3}"));
                }
            }
        }
    }
}
