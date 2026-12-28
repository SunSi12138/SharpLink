namespace SharpLink.Abstractions.Capabilities;

/// <summary>Optional control of a server's live per-connection and server-wide active RPC limits.</summary>
/// <remarks>
/// These limits apply to future call admissions. A reduction must not cancel calls
/// that already hold capacity. Connection and handshake admission are separate capabilities.
/// </remarks>
public interface ISharpLinkServerCallCapacityControl
{
    /// <summary>Attempts to publish the two active call limits atomically.</summary>
    /// <remarks>Invalid limits remain argument exceptions; expected rejection must not update either limit.</remarks>
    SharpLinkRuntimeConfigurationUpdateResult UpdateCallCapacity(
        int maxConcurrentCallsPerConnection,
        int maxConcurrentCallsPerServer);
}
