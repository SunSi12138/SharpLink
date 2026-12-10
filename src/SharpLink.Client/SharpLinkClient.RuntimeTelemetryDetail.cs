namespace SharpLink.Client;

internal sealed partial class SharpLinkClient : ISharpLinkTelemetryDetailControl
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
            if (IsRuntimeConfigurationPublicationClosed(DialPhase))
                return LifecycleClosed($"Telemetry detail policy cannot be updated while the Client lifecycle is {LifecycleState}.");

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
}
