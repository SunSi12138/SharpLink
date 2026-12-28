namespace SharpLink.Client;

internal sealed partial class SharpLinkClient : ISharpLinkClientEndpointAdmissionControl
{
    private ulong _endpointAdmissionPolicyGeneration;

    public SharpLinkEndpointAdmissionPolicySnapshot GetEndpointAdmissionPolicySnapshot()
    {
        lock (_stateGate)
        {
            return new SharpLinkEndpointAdmissionPolicySnapshot(
                _endpointAdmissionPolicyGeneration,
                GetEndpointAdmissionPolicyKind(_endpointAdmissionPolicy));
        }
    }

    SharpLinkRuntimeConfigurationUpdateResult ISharpLinkClientEndpointAdmissionControl.UpdateEndpointAdmissionPolicy(
        ISharpLinkEndpointAdmissionPolicy policy)
        => UpdateEndpointAdmissionPolicyCore(policy);

    SharpLinkRuntimeConfigurationUpdateResult ISharpLinkClientEndpointAdmissionControl.DisableEndpointAdmissionPolicy()
        => DisableEndpointAdmissionPolicyCore();

    private static SharpLinkEndpointAdmissionPolicyKind GetEndpointAdmissionPolicyKind(
        ISharpLinkEndpointAdmissionPolicy? policy)
        => policy switch
        {
            null => SharpLinkEndpointAdmissionPolicyKind.Disabled,
            SharpLinkCircuitBreaker => SharpLinkEndpointAdmissionPolicyKind.CircuitBreaker,
            _ => SharpLinkEndpointAdmissionPolicyKind.Custom
        };
}
