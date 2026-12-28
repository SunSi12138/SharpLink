namespace SharpLink.Client;

/// <summary>Runtime RPC session flush controls for <see cref="ISharpLinkClient"/>.</summary>
public static class SharpLinkClientRpcSessionFlushExtensions
{
    /// <summary>Gets the currently published RPC session flush-policy generation.</summary>
    public static SharpLinkRpcSessionFlushPolicySnapshot GetRpcSessionFlushPolicySnapshot(
        this ISharpLinkClient client)
    {
        ArgumentNullException.ThrowIfNull(client);
        return client is ISharpLinkRpcSessionFlushControl runtime
            ? runtime.GetRpcSessionFlushPolicySnapshot()
            : throw new NotSupportedException(
                "This ISharpLinkClient implementation does not expose runtime RPC session flush configuration.");
    }

    /// <summary>
    /// Attempts to atomically publish the RPC session flush policy, returning a structured result for
    /// expected lifecycle or implementation-support rejection.
    /// </summary>
    public static SharpLinkRuntimeConfigurationUpdateResult UpdateRpcSessionFlushPolicy(
        this ISharpLinkClient client,
        int flushSizeThreshold,
        TimeSpan maxLatency)
    {
        ArgumentNullException.ThrowIfNull(client);
        RpcSessionFlushOptions.Validate(flushSizeThreshold, maxLatency);
        return client is ISharpLinkRpcSessionFlushControl runtime
            ? runtime.UpdateRpcSessionFlushPolicy(flushSizeThreshold, maxLatency)
            : SharpLinkRuntimeConfigurationUpdateResult.Failure(
                SharpLinkRuntimeConfigurationUpdateFailureCode.UnsupportedByImplementation,
                "This ISharpLinkClient implementation does not support structured runtime RPC session flush configuration.");
    }
}

internal sealed partial class SharpLinkClient : ISharpLinkRpcSessionFlushControl
{
    SharpLinkRpcSessionFlushPolicySnapshot ISharpLinkRpcSessionFlushControl.GetRpcSessionFlushPolicySnapshot()
    {
        var current = GetRpcSessionFlushPolicyState().Capture();
        return new SharpLinkRpcSessionFlushPolicySnapshot(
            current.Generation,
            current.FlushSizeThreshold,
            current.MaxLatency);
    }

    SharpLinkRuntimeConfigurationUpdateResult ISharpLinkRpcSessionFlushControl.UpdateRpcSessionFlushPolicy(
        int flushSizeThreshold,
        TimeSpan maxLatency)
    {
        RpcSessionFlushOptions.Validate(flushSizeThreshold, maxLatency);
        lock (_stateGate)
        {
            var state = DialPhase;
            if (IsRuntimeConfigurationPublicationClosed(state))
            {
                return LifecycleClosed(
                    $"RPC session flush configuration cannot be updated while the client lifecycle is {LifecycleState}.");
            }

            GetRpcSessionFlushPolicyState().Publish(flushSizeThreshold, maxLatency);
            return SharpLinkRuntimeConfigurationUpdateResult.Success();
        }
    }

    private RpcSessionFlushPolicyState GetRpcSessionFlushPolicyState()
        => _requestCompressionPolicy.GetOrCreateSessionFlushPolicyState(
            _rpcSessionFlushOptions,
            _runtimeContext.PerformanceProfile);
}
