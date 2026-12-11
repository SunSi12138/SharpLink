namespace SharpLink.Abstractions;

/// <summary>Optional live control of a client-owned custom endpoint admission policy.</summary>
public interface ISharpLinkClientEndpointAdmissionControl
{
    /// <summary>Gets the published endpoint admission mode and generation.</summary>
    SharpLinkEndpointAdmissionPolicySnapshot GetEndpointAdmissionPolicySnapshot();

    /// <summary>Attempts to publish a custom endpoint admission policy for future attempts.</summary>
    SharpLinkRuntimeConfigurationUpdateResult TryUpdateEndpointAdmissionPolicy(ISharpLinkEndpointAdmissionPolicy policy);

    /// <summary>Attempts to disable custom endpoint admission.</summary>
    SharpLinkRuntimeConfigurationUpdateResult TryDisableEndpointAdmissionPolicy();
}
