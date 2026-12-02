using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace SharpLink.UnitTests.Abstractions;

[NotInParallel]
public sealed class SharpLinkCallMetricStatusTests
{
    private const long ContractId = 0x10010200001;
    private const long MethodId = 0x10010200002;
    private const string Started = "sharplink.calls.started";
    private const string Active = "sharplink.calls.active";
    private const string Failed = "sharplink.calls.failed";
    private const string Completed = "sharplink.calls.completed";
    private const string Duration = "sharplink.calls.duration";

    [Test]
    public void StatusFormattingShouldPreserveDefinedNamesAndUndefinedNumerics()
    {
        foreach (var code in Enum.GetValues<SharpLinkErrorCode>())
            Ensure(SharpLinkTelemetry.GetMetricStatusName(code) == code.ToString(), $"declared error code {code}");

        foreach (var value in new[] { -1, int.MinValue, int.MaxValue })
        {
            var code = (SharpLinkErrorCode)value;
            Ensure(!Enum.IsDefined(code), $"representative undefined code {value}");
            Ensure(SharpLinkTelemetry.GetMetricStatusName(code) == code.ToString(), $"undefined numeric status {value}");
        }
    }

    [Test]
    public void StatusMetricsShouldPreserveTagTypesTextAndExactlyOnceCallbacks()
    {
        var method = new RpcMethodDescriptor(ContractId, MethodId, RpcMethodKind.Unary,
            HasResponsePayload: true, HasClientStreams: false, HasMethodTimeout: false, MethodTimeout: null);
        var observations = new List<Observation>();
        using var listener = CreateCallMetricListener(observations);
        listener.Start();

        Verify(new SharpLinkException(SharpLinkErrorCode.Unavailable, "Unavailable"), "Unavailable");
        Verify(new SharpLinkException(SharpLinkErrorCode.ResourceExhausted, "Exhausted"), "ResourceExhausted");
        Verify(new OperationCanceledException(), "Cancelled");
        Verify(new InvalidOperationException(), "Internal");
        Verify(null, "Ok");
        return;

        void Verify(Exception? error, string expectedStatus)
        {
            observations.Clear();
            var scope = SharpLinkTelemetry.StartClientCall(method);
            scope.Complete(error);
            scope.Complete(error);

            var failed = error is not null;
            Ensure(observations.Count == 5, "all five measurements publish once in order");
            Ensure(observations[0] == new Observation(Started, 1, null, 3, "client", ContractId, MethodId) &&
                   observations[1] == new Observation(Active, 1, null, 3, "client", ContractId, MethodId) &&
                   observations[3] == new Observation(Active, -1, null, 3, "client", ContractId, MethodId),
                "started and active measurements preserve numeric IDs, side, value, and dimensions");
            Ensure(observations[2] == new Observation(failed ? Failed : Completed, 1,
                failed ? expectedStatus : null, failed ? 4 : 3, "client", ContractId, MethodId),
                "completion counter preserves numeric IDs, status, value, and dimensions");
            var duration = observations[4];
            Ensure(duration.Name == Duration && duration.Value >= 0 && duration.Status == expectedStatus &&
                   duration.TagCount == 4 && duration.Side == "client" && Equals(duration.Contract, ContractId) &&
                   Equals(duration.Method, MethodId), "duration preserves status and numeric ID dimensions");
            EnsureSharedIds(observations);
        }
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public void SampledOutCallObservesMetricsWhenTheyBecomeEnabled(bool enableMeterInSampler)
    {
        var method = new RpcMethodDescriptor(ContractId, MethodId, RpcMethodKind.Unary, true, false, false, null);
        var observations = new List<Observation>();
        using var meter = CreateCallMetricListener(observations);
        var unobserved = SharpLinkTelemetry.StartClientCall(method);
        var clientSource = SharpLinkTelemetry.ClientActivitySource;
        var samples = 0;
        var activities = 0;
        ActivitySamplingResult Sample()
        {
            samples++;
            if (enableMeterInSampler)
                meter.Start();
            return ActivitySamplingResult.None;
        }
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => ReferenceEquals(source, clientSource),
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => Sample(),
            SampleUsingParentId = (ref ActivityCreationOptions<string> _) => Sample(),
            ActivityStarted = _ => activities++
        };
        ActivitySource.AddActivityListener(listener);
        var call = SharpLinkTelemetry.StartClientCall(method);
        if (!enableMeterInSampler)
            meter.Start();
        unobserved.Complete();
        call.Complete();
        call.Complete();

        Ensure(samples == 1 && activities == 0,
            $"expected one sampling decision and no activity, observed {samples} decisions and {activities} starts");
        if (enableMeterInSampler)
        {
            Ensure(observations.Count == 5, "the sampler enabled metrics before start was recorded");
            Ensure(observations[0].Name == Started && observations[1] is { Name: Active, Value: 1 },
                "start precedes the active increment");
        }
        else
        {
            Ensure(observations.Count == 2, "late attachment observes completion but cannot start a duration");
        }
        var completion = enableMeterInSampler ? 2 : 0;
        Ensure(observations[completion].Name == Completed && observations[completion + 1] is { Name: Active, Value: -1 },
            "completion precedes the active decrement");
        if (enableMeterInSampler)
            Ensure(observations[4].Name == Duration, "duration follows active decrement");
        EnsureSharedIds(observations);
    }

    private static MeterListener CreateCallMetricListener(List<Observation> observations)
    {
        var listener = new MeterListener();
        listener.InstrumentPublished = static (instrument, observer) =>
        {
            if (instrument.Meter.Name == "SharpLink" && instrument.Name is Started or Active or Failed or Completed or Duration)
                observer.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
            observations.Add(Observe(instrument, value, tags)));
        listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) =>
            observations.Add(Observe(instrument, value, tags)));
        return listener;
    }

    private static void EnsureSharedIds(List<Observation> observations)
    {
        var first = observations[0];
        Ensure(first.Contract is long contract && contract == ContractId && first.Method is long method && method == MethodId,
            "method identity tags are Int64 values");
        foreach (var observation in observations)
            Ensure(ReferenceEquals(first.Contract, observation.Contract) && ReferenceEquals(first.Method, observation.Method),
                "all enabled measurements in this call share its identity tags");
    }

    private static Observation Observe(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        string? status = null;
        string? side = null;
        object? contract = null;
        object? method = null;
        foreach (var tag in tags)
        {
            switch (tag.Key)
            {
                case "rpc.side": side = tag.Value as string; break;
                case "rpc.sharplink.contract_id": contract = tag.Value; break;
                case "rpc.sharplink.method_id": method = tag.Value; break;
                case "rpc.sharplink.status": status = tag.Value as string; break;
            }
        }

        return new Observation(instrument.Name, value, status, tags.Length, side, contract, method);
    }

    private static void Ensure(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private readonly record struct Observation(
        string Name, double Value, string? Status, int TagCount, string? Side, object? Contract, object? Method);
}
