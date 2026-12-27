using System.Diagnostics;
using System.Linq;

namespace SharpLink.UnitTests.Abstractions;

[NotInParallel]
public sealed class SharpLinkActivityTagTests
{
    [Test]
    [Arguments(true, false)]
    [Arguments(true, true)]
    [Arguments(false, false)]
    [Arguments(false, true)]
    public void RetryTagsRespectObserverTimingAndOwnership(bool requestFull, bool collisions)
    {
        var method = new RpcMethodDescriptor(0x100000001, 0x200000002, RpcMethodKind.Unary, true, false, false, null);
        var identity = new RpcMetricIdentity(method);
        // ActivitySource constructors consult registered listeners before the owning
        // static property is assigned. Finish initialization before registering ours.
        var clientSource = SharpLinkTelemetry.ClientActivitySource;
        var serverSource = SharpLinkTelemetry.ServerActivitySource;
        using var parent = new Activity("parent").SetIdFormat(ActivityIdFormat.W3C).Start();
        var sampled = new List<ActivityTagsCollection>();
        var started = new List<Activity>();
        var fullAtStart = new List<bool>();
        var stopped = new List<Activity>();
        var valid = true;
        var clientSelected = false;
        var serverSelected = false;
        var filteredSamples = 0;
        using var listener = new ActivityListener
        {
            ShouldListenTo = source =>
            {
                if (ReferenceEquals(source, clientSource))
                    clientSelected = true;
                else if (ReferenceEquals(source, serverSource))
                    serverSelected = true;
                else
                    return false;
                return true;
            },
            Sample = Sample<ActivityContext>,
            SampleUsingParentId = Sample<string>,
            ActivityStarted = activity =>
            {
                if (!IsOurParent(activity.Parent))
                    return;
                // Record failures here. Exceptions from observers are deliberately isolated.
                started.Add(activity);
                fullAtStart.Add(activity.IsAllDataRequested);
                valid &= activity.Status == ActivityStatusCode.Unset &&
                    activity.TagObjects.Count() == (collisions ? 2 : 0);
                if (collisions)
                {
                    valid &= Equals(activity.GetTagItem("rpc.system"), "sampler") &&
                        Equals(activity.GetTagItem("observer"), started.Count);
                    activity.SetTag("rpc.sharplink.method_id", "started");
                    if (activity.OperationName == "sharplink.rpc.attempt")
                        activity.SetTag("rpc.sharplink.attempt", "started");
                    if (activity.Kind == ActivityKind.Server)
                        activity.SetTag("rpc.sharplink.request_id", "started");
                    if (started.Count == 2)
                        activity.SetTag("error.type", "started");
                }
            },
            ActivityStopped = activity =>
            {
                if (IsOurParent(activity.Parent))
                    stopped.Add(activity);
            }
        };
        ActivitySource.AddActivityListener(listener);
        Ensure(clientSelected && serverSelected && clientSource.HasListeners() && serverSource.HasListeners(),
            $"source registration selected client={clientSelected}, server={serverSelected}, " +
            $"attached client={clientSource.HasListeners()}, server={serverSource.HasListeners()}");

        var call = SharpLinkTelemetry.StartClientCall(method, identity);
        var first = SharpLinkTelemetry.StartClientAttempt(method, 1, identity);
        var beforeFailure = Activity.Current?.GetTagItem("error.type");
        var firstNumber = Activity.Current?.GetTagItem("rpc.sharplink.attempt");
        first.CompleteWireUnavailable();
        first.Complete();
        var second = SharpLinkTelemetry.StartClientAttempt(method, 2, identity);
        second.Complete();
        call.Complete();
        const long request = 0x300000003;
        var server = SharpLinkTelemetry.StartServerCall(method, request, identity);
        server.Complete();

        Ensure(valid && sampled.Count == 4 && started.Count == 4 && stopped.Count == 4 &&
            ReferenceEquals(Activity.Current, parent),
            $"sampling={sampled.Count}, filtered={Volatile.Read(ref filteredSamples)}, " +
            $"starts={started.Count}, stops={stopped.Count}, " +
            $"activities client={call.HasActivity}, attempts={first.HasActivity}/{second.HasActivity}, server={server.HasActivity}, " +
            $"callback values valid={valid}, parent restored={ReferenceEquals(Activity.Current, parent)}");
        Ensure(stopped.SequenceEqual(new[] { started[1], started[2], started[0], started[3] }), "stop order");
        var fromStart = collisions ? "started" : null;
        Ensure(Equals(beforeFailure, fromStart) && Equals(firstNumber, fullAtStart[1] ? 1 : fromStart),
            "attempt tags are available when Start returns and error.type changes only on failure");
        for (var index = 0; index < started.Count; index++)
        {
            var span = started[index];
            var tags = sampled[index];
            Ensure(tags.Count == (collisions ? 2 : 0) && (!collisions ||
                Equals(tags["observer"], index + 1) && Equals(tags["rpc.system"], "sampler")),
                "later tag writes must leave retained sampling tags intact");
            Ensure(span.TagObjects.Select(pair => pair.Key).Distinct().Count() == span.TagObjects.Count(),
                "an observer-provided key must be updated in place");
            // A process-wide listener can independently upgrade any of the four spans.
            // The product must honor the actual decision from Start through completion.
            var full = fullAtStart[index];
            Ensure((!requestFull || full) && span.IsAllDataRequested == full, $"sampling on span {index}");
            Ensure(span.Status == (index == 1 ? ActivityStatusCode.Error : ActivityStatusCode.Ok), "terminal status");
            var attempt = index is 1 or 2;
            var expectedParent = attempt ? started[0] : parent;
            Ensure(ReferenceEquals(span.Parent, expectedParent) && span.TraceId == expectedParent.TraceId &&
                span.ParentSpanId == expectedParent.SpanId, "W3C parent relationship");
            Check("observer", collisions ? index + 1 : null);
            Check("rpc.system", full ? "sharplink" : collisions ? "sampler" : null);
            Check("rpc.sharplink.method_kind", full ? nameof(RpcMethodKind.Unary) : null);
            Check("rpc.sharplink.contract_id", full ? identity.ContractTag : null);
            Check("rpc.sharplink.method_id", full ? identity.MethodTag : fromStart);
            Check("rpc.sharplink.attempt", attempt ? (full ? index : fromStart) : null);
            Check("rpc.sharplink.request_id", index == 3 ? (full ? request : fromStart) : null);
            Check("error.type", index == 1 ? typeof(SharpLinkException).FullName : null);

            void Check(string key, object? expected)
                => Ensure(Equals(span.GetTagItem(key), expected), $"unexpected {key} on span {index}");
        }

        // Activity listeners are process-wide. Filter before reading SamplingTags or
        // touching any callback-owned state, including when another test overlaps ours.
        bool IsOurParent(Activity? candidate)
            => ReferenceEquals(candidate, parent) || ReferenceEquals(candidate?.Parent, parent);

        ActivitySamplingResult Sample<T>(ref ActivityCreationOptions<T> options) where T : notnull
        {
            if (!IsOurParent(Activity.Current))
            {
                Interlocked.Increment(ref filteredSamples);
                return ActivitySamplingResult.None;
            }
            var tags = options.SamplingTags;
            valid &= options.Tags is null && tags.Count == 0;
            sampled.Add(tags);
            if (collisions)
            {
                tags.Add("observer", sampled.Count);
                tags.Add("rpc.system", "sampler");
            }
            return requestFull ? ActivitySamplingResult.AllDataAndRecorded : ActivitySamplingResult.PropagationData;
        }
    }

    private static void Ensure(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
