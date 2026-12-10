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

    public void UpdateEndpointAdmissionPolicy(ISharpLinkEndpointAdmissionPolicy policy)
        => ThrowIfEndpointAdmissionPublicationRejected(TryUpdateEndpointAdmissionPolicyCore(policy));

    public void DisableEndpointAdmissionPolicy()
        => ThrowIfEndpointAdmissionPublicationRejected(TryDisableEndpointAdmissionPolicyCore());

    SharpLinkRuntimeConfigurationUpdateResult ISharpLinkClientEndpointAdmissionControl.TryUpdateEndpointAdmissionPolicy(
        ISharpLinkEndpointAdmissionPolicy policy)
        => TryUpdateEndpointAdmissionPolicyCore(policy);

    SharpLinkRuntimeConfigurationUpdateResult ISharpLinkClientEndpointAdmissionControl.TryDisableEndpointAdmissionPolicy()
        => TryDisableEndpointAdmissionPolicyCore();

    private static void ThrowIfEndpointAdmissionPublicationRejected(SharpLinkRuntimeConfigurationUpdateResult result)
    {
        if (!result.Succeeded)
            throw new InvalidOperationException(result.Message ?? "Endpoint admission publication was rejected.");
    }

    private static SharpLinkEndpointAdmissionPolicyKind GetEndpointAdmissionPolicyKind(
        ISharpLinkEndpointAdmissionPolicy? policy)
        => policy switch
        {
            null => SharpLinkEndpointAdmissionPolicyKind.Disabled,
            SharpLinkCircuitBreaker => SharpLinkEndpointAdmissionPolicyKind.CircuitBreaker,
            _ => SharpLinkEndpointAdmissionPolicyKind.Custom
        };
}
