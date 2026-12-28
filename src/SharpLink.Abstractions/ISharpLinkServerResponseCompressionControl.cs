namespace SharpLink.Abstractions.Capabilities;

/// <summary>Optional live control of the server's local outbound compression policy.</summary>
public interface ISharpLinkServerResponseCompressionControl
{
    /// <summary>Attempts to publish the policy captured by future Response and outbound StreamData decisions.</summary>
    /// <remarks>
    /// Invalid input remains an argument exception and expected rejection leaves the current policy unchanged.
    /// This does not change provider advertisement, inbound decoding, or the peer's response-compression preference.
    /// </remarks>
    SharpLinkRuntimeConfigurationUpdateResult UpdateResponseCompressionPolicy(SharpLinkCompressionSendPolicy policy);
}
