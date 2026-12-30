using System.Runtime.CompilerServices;

namespace SharpLink.Server;

internal sealed partial class SharpLinkServer : ISharpLinkTelemetryDetailControl
{
    private SharpLinkTelemetryDetailGeneration? _telemetryDetailGeneration;
    internal PeerTransportRole? TelemetryTransportRole { get; set; }

    SharpLinkTelemetryDetailPolicySnapshot ISharpLinkTelemetryDetailControl.GetTelemetryDetailPolicySnapshot()
    {
        var current = CaptureTelemetryDetailGeneration();
        return new SharpLinkTelemetryDetailPolicySnapshot(current.Generation, current.Mode);
    }

    SharpLinkRuntimeConfigurationUpdateResult ISharpLinkTelemetryDetailControl.UpdateTelemetryDetailPolicy(
        SharpLinkTelemetryDetailMode mode)
    {
        SharpLinkTelemetryDetailExtensions.Validate(mode);
        lock (_stateGate)
        {
            var state = CurrentState;
            if (_lifecycle.HasStopStarted || IsRuntimeConfigurationPublicationClosed(state))
                return LifecycleClosed($"Telemetry detail policy cannot be updated while the server is {state}.");

            var current = CaptureTelemetryDetailGeneration();
            if (current.Mode == mode)
                return SharpLinkRuntimeConfigurationUpdateResult.Success();
            if (current.Generation == ulong.MaxValue)
                throw new InvalidOperationException("Telemetry detail policy generation is exhausted.");

            Volatile.Write(
                ref _telemetryDetailGeneration,
                new SharpLinkTelemetryDetailGeneration(current.Generation + 1, mode));
            return SharpLinkRuntimeConfigurationUpdateResult.Success();
        }
    }

    private SharpLinkTelemetryDetailGeneration CaptureTelemetryDetailGeneration()
    {
        var current = Volatile.Read(ref _telemetryDetailGeneration);
        if (current is not null)
            return current;

        var initial = new SharpLinkTelemetryDetailGeneration(
            generation: 0,
            SharpLinkTelemetryDetailMode.Detailed);
        return Interlocked.CompareExchange(ref _telemetryDetailGeneration, initial, null) ?? initial;
    }

    private SharpLinkTelemetry.CallScope StartServerTelemetryCall(
        RpcMethodDescriptor method,
        long requestId,
        RpcMetricIdentity? metricIdentity)
    {
        var detail = CaptureTelemetryDetailGeneration().Mode;
        return SharpLinkTelemetry.StartServerCall(
            method,
            detail == SharpLinkTelemetryDetailMode.Detailed ? requestId : 0,
            metricIdentity, PeerOptions is null ? TelemetryTransportRole : PeerTransportRole.Listener);
    }

    // The old observer had its own async ExecutionContext boundary. Keep that isolation
    // when completing a transferred scope: synchronous application Meter callbacks must
    // not change the context used by response dispatch or exception mapping.
    internal static void CompleteDeferredServerMetrics(ref SharpLinkTelemetry.CallScope telemetry, Exception? exception = null)
    {
        if (!telemetry.IsEnabled)
            return;
        var scope = telemetry;
        telemetry = default;
        CompleteDeferredServerMetricsInContext(scope, exception).GetAwaiter().GetResult();
    }

#pragma warning disable CS1998 // Synchronous async entry restores ExecutionContext on exit.
    private static async ValueTask CompleteDeferredServerMetricsInContext(
        SharpLinkTelemetry.CallScope telemetry, Exception? exception)
        => telemetry.Complete(exception);
#pragma warning restore CS1998

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private static async ValueTask ObserveServerCallAsync(
        ValueTask invocation,
        SharpLinkTelemetry.CallScope telemetry)
    {
        try
        {
            await invocation.ConfigureAwait(false);
            telemetry.Complete();
        }
        catch (Exception exception)
        {
            telemetry.Complete(exception);
            throw;
        }
    }
}
