namespace SharpLink.Abstractions.Capabilities;

/// <summary>Optional live control of a client's reconnect timing policy.</summary>
/// <remarks>Does not own initial-connect admission or logical RPC retries.</remarks>
public interface ISharpLinkClientReconnectControl
{
    /// <summary>Gets the currently published immutable reconnect policy.</summary>
    SharpLinkReconnectPolicy GetReconnectPolicy();

    /// <summary>Attempts to publish a complete reconnect policy and reschedule previously armed waits.</summary>
    /// <remarks>
    /// An in-flight dial is not canceled. Equal values do not replace the current publication.
    /// Invalid input remains an argument exception, and expected rejection leaves the policy unchanged.
    /// </remarks>
    SharpLinkRuntimeConfigurationUpdateResult UpdateReconnectPolicy(SharpLinkReconnectPolicy policy);
}
