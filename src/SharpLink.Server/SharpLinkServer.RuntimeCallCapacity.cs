namespace SharpLink.Server;

internal sealed partial class SharpLinkServer : ISharpLinkServerCallCapacityControl
{
    SharpLinkRuntimeConfigurationUpdateResult ISharpLinkServerCallCapacityControl.TryUpdateCallCapacity(
        int maxConcurrentCallsPerConnection,
        int maxConcurrentCallsPerServer)
    {
        var candidate = ServerCallCapacityLimits.CreateValidated(
            maxConcurrentCallsPerConnection,
            maxConcurrentCallsPerServer);

        lock (_stateGate)
        {
            var state = CurrentState;
            if (_lifecycle.HasStopStarted || IsRuntimeConfigurationPublicationClosed(state))
                return LifecycleClosed("Call-capacity publication is sealed because the server is stopping.");

            _callAdmission.UpdateLimits(candidate);
            return SharpLinkRuntimeConfigurationUpdateResult.Success();
        }
    }
}
