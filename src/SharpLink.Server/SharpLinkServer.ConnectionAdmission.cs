namespace SharpLink.Server;

internal sealed partial class SharpLinkServer : ISharpLinkServerConnectionAdmissionControl
{
    SharpLinkRuntimeConfigurationUpdateResult ISharpLinkServerConnectionAdmissionControl.TryUpdateConnectionAdmission(
        int maxConcurrentConnections,
        int maxConcurrentHandshakes)
    {
        var candidate = ServerConnectionAdmission.AdmissionTargets.Create(
            maxConcurrentConnections, maxConcurrentHandshakes);

        // Serialize against both the graceful Stop seal and terminal failure, which can
        // publish Faulted without entering the connection registry gate.
        lock (_stateGate)
        {
            var state = CurrentState;
            if (_lifecycle.HasStopStarted || IsRuntimeConfigurationPublicationClosed(state))
                return LifecycleClosed("Connection admission publication is sealed because the server is stopping.");

            _connectionAdmission.PublishTargets(candidate);
            return SharpLinkRuntimeConfigurationUpdateResult.Success();
        }
    }
}
