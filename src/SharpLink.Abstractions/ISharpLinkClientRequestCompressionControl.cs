namespace SharpLink.Abstractions.Capabilities;

/// <summary>Optional live control of the client's local outbound request compression policy.</summary>
public interface ISharpLinkClientRequestCompressionControl
{
    /// <summary>Attempts to publish the policy captured by future Request and outbound StreamData decisions.</summary>
    /// <remarks>
    /// Invalid input remains an argument exception and expected rejection leaves the current policy unchanged.
    /// This does not change inbound decoding or the separately reconciled response-compression preference.
    /// </remarks>
    SharpLinkRuntimeConfigurationUpdateResult UpdateRequestCompressionPolicy(SharpLinkCompressionSendPolicy policy);
}
