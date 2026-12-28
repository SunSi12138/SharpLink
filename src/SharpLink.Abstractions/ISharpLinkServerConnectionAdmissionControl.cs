namespace SharpLink.Abstractions.Capabilities;

/// <summary>Optional live bounds for accepted connections and in-flight handshakes.</summary>
/// <remarks>Published limits apply only to future admissions. Existing leases stay owned by their connections.</remarks>
public interface ISharpLinkServerConnectionAdmissionControl
{
    /// <summary>Attempts to publish the connection and handshake targets as one validated pair.</summary>
    /// <param name="maxConcurrentConnections">A positive accepted-connection limit.</param>
    /// <param name="maxConcurrentHandshakes">A positive handshake limit no greater than the connection limit,
    /// or zero to use the connection limit instead of a separate bound.</param>
    /// <remarks>Invalid arguments remain exceptions. Expected rejection does not update the current targets.</remarks>
    SharpLinkRuntimeConfigurationUpdateResult UpdateConnectionAdmission(
        int maxConcurrentConnections,
        int maxConcurrentHandshakes);
}
