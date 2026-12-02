using System.Diagnostics.Metrics;

namespace SharpLink.UnitTests.Abstractions;

[NotInParallel]
public sealed class SharpLinkCallMetricStatusTests
{
    private const long ContractId = 0x10010200001;
    private const long MethodId = 0x10010200002;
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
        using var listener = new MeterListener();
        listener.InstrumentPublished = static (instrument, observer) =>
        {
            if (instrument.Meter.Name == "SharpLink" && instrument.Name is Failed or Completed or Duration)
                observer.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
            observations.Add(Observe(instrument, value, tags)));
        listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) =>
            observations.Add(Observe(instrument, value, tags)));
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
            Ensure(observations.Count == 2, "completion and duration each publish once");
            Ensure(observations[0] == new Observation(failed ? Failed : Completed, 1,
                failed ? expectedStatus : null, failed ? 4 : 3, "client", ContractId, MethodId),
                "completion counter preserves numeric IDs, status, value, and dimensions");
            var duration = observations[1];
            Ensure(duration.Name == Duration && duration.Value >= 0 && duration.Status == expectedStatus &&
                   duration.TagCount == 4 && duration.Side == "client" && Equals(duration.Contract, ContractId) &&
                   Equals(duration.Method, MethodId), "duration preserves status and numeric ID dimensions");
        }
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
