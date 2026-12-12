namespace SharpLink.Server;

/// <summary>Runtime RPC session flush controls for <see cref="ISharpLinkServer"/>.</summary>
public static class SharpLinkServerRpcSessionFlushExtensions
{
    /// <summary>Gets the currently published RPC session flush-policy generation.</summary>
    public static SharpLinkRpcSessionFlushPolicySnapshot GetRpcSessionFlushPolicySnapshot(
        this ISharpLinkServer server)
    {
        ArgumentNullException.ThrowIfNull(server);
        return server is ISharpLinkRpcSessionFlushControl runtime
            ? runtime.GetRpcSessionFlushPolicySnapshot()
            : throw new NotSupportedException(
                "This ISharpLinkServer implementation does not expose runtime RPC session flush configuration.");
    }

    /// <summary>Publishes a live RPC session flush policy, throwing if publication is rejected.</summary>
    /// <remarks>
    /// Compatibility adapter. New callers should use <see cref="TryUpdateRpcSessionFlushPolicy"/>
    /// to handle expected runtime rejection or opt in through <see cref="ISharpLinkRpcSessionFlushControl"/>.
    /// </remarks>
    public static void UpdateRpcSessionFlushPolicy(
        this ISharpLinkServer server,
        int flushSizeThreshold,
        TimeSpan maxLatency)
    {
        var result = TryUpdateRpcSessionFlushPolicy(server, flushSizeThreshold, maxLatency);
        if (result.Succeeded)
            return;
        if (result.FailureCode == SharpLinkRuntimeConfigurationUpdateFailureCode.UnsupportedByImplementation)
            throw new NotSupportedException(result.Message);
        throw new InvalidOperationException(result.Message ?? "RPC session flush configuration was rejected.");
    }

    /// <summary>
    /// Attempts to atomically publish the RPC session flush policy, returning a structured result for
    /// expected lifecycle or implementation-support rejection.
    /// </summary>
    public static SharpLinkRuntimeConfigurationUpdateResult TryUpdateRpcSessionFlushPolicy(
        this ISharpLinkServer server,
        int flushSizeThreshold,
        TimeSpan maxLatency)
    {
        ArgumentNullException.ThrowIfNull(server);
        RpcSessionFlushOptions.Validate(flushSizeThreshold, maxLatency);
        return server is ISharpLinkRpcSessionFlushControl runtime
            ? runtime.TryUpdateRpcSessionFlushPolicy(flushSizeThreshold, maxLatency)
            : SharpLinkRuntimeConfigurationUpdateResult.Failure(
                SharpLinkRuntimeConfigurationUpdateFailureCode.UnsupportedByImplementation,
                "This ISharpLinkServer implementation does not support structured runtime RPC session flush configuration.");
    }
}

internal sealed partial class SharpLinkServer : ISharpLinkRpcSessionFlushControl
{
    SharpLinkRpcSessionFlushPolicySnapshot ISharpLinkRpcSessionFlushControl.GetRpcSessionFlushPolicySnapshot()
    {
        var current = GetRpcSessionFlushPolicyState().Capture();
        return new SharpLinkRpcSessionFlushPolicySnapshot(
            current.Generation,
            current.FlushSizeThreshold,
            current.MaxLatency);
    }

    SharpLinkRuntimeConfigurationUpdateResult ISharpLinkRpcSessionFlushControl.TryUpdateRpcSessionFlushPolicy(
        int flushSizeThreshold,
        TimeSpan maxLatency)
    {
        RpcSessionFlushOptions.Validate(flushSizeThreshold, maxLatency);
        lock (_stateGate)
        {
            var state = CurrentState;
            if (_lifecycle.HasStopStarted || IsRuntimeConfigurationPublicationClosed(state))
            {
                return LifecycleClosed(
                    $"RPC session flush configuration cannot be updated while the server is {state}.");
            }

            GetRpcSessionFlushPolicyState().Publish(flushSizeThreshold, maxLatency);
            return SharpLinkRuntimeConfigurationUpdateResult.Success();
        }
    }

    private RpcSessionFlushPolicyState GetRpcSessionFlushPolicyState()
        => _responseCompressionPolicy.GetOrCreateSessionFlushPolicyState(
            _rpcSessionFlushOptions,
            _runtimeContext.PerformanceProfile);
}
