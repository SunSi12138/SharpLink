namespace SharpLink.Runtime;

/// <summary>Optional live RPC session flush configuration implemented by a client or server.</summary>
/// <remarks>
/// This is distinct from the core client/server lifecycle. Implementations expose this
/// capability only when they can atomically publish their own live session flush policy.
/// </remarks>
public interface ISharpLinkRpcSessionFlushControl
{
    /// <summary>Gets the current immutable flush-policy generation.</summary>
    SharpLinkRpcSessionFlushPolicySnapshot GetRpcSessionFlushPolicySnapshot();

    /// <summary>
    /// Attempts to publish the flush threshold and maximum batching latency for owned sessions.
    /// </summary>
    /// <remarks>
    /// Invalid arguments remain exceptions. Expected runtime rejection is reported as a typed
    /// result without updating the current policy. Both values must be positive.
    /// </remarks>
    SharpLinkRuntimeConfigurationUpdateResult TryUpdateRpcSessionFlushPolicy(
        int flushSizeThreshold,
        TimeSpan maxLatency);
}
