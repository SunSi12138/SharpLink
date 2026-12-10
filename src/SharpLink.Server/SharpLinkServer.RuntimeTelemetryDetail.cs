namespace SharpLink.Server;

internal sealed partial class SharpLinkServer : ISharpLinkTelemetryDetailControl
{
    private SharpLinkTelemetryDetailGeneration? _telemetryDetailGeneration;

    SharpLinkTelemetryDetailPolicySnapshot ISharpLinkTelemetryDetailControl.GetTelemetryDetailPolicySnapshot()
    {
        var current = CaptureTelemetryDetailGeneration();
        return new SharpLinkTelemetryDetailPolicySnapshot(current.Generation, current.Mode);
    }

    SharpLinkRuntimeConfigurationUpdateResult ISharpLinkTelemetryDetailControl.TryUpdateTelemetryDetailPolicy(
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
            metricIdentity);
    }
}
