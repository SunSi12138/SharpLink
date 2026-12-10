namespace SharpLink.Client;

internal sealed partial class SharpLinkClient
{
    internal SharpLinkRuntimeConfigurationUpdateResult TryUpdateLoadBalancingCore(
        SharpLinkLoadBalancingStrategy strategy)
    {
        if (!Enum.IsDefined(strategy))
            throw new ArgumentOutOfRangeException(nameof(strategy));

        lock (_stateGate)
        {
            var state = DialPhase;
            if (IsRuntimeConfigurationPublicationClosed(state))
                return LifecycleClosed($"Endpoint selection policy cannot be updated while the client is {state}.");
            if (_cluster is null)
                return ModeConflict("Fixed-endpoint clients do not support endpoint-selection policy updates.");

            _cluster.UpdateLoadBalancing(strategy);
            return SharpLinkRuntimeConfigurationUpdateResult.Success();
        }
    }

    internal SharpLinkRuntimeConfigurationUpdateResult TryUpdateEndpointSelectorCore(
        ISharpLinkEndpointSelector selector)
    {
        ArgumentNullException.ThrowIfNull(selector);

        lock (_stateGate)
        {
            var state = DialPhase;
            if (IsRuntimeConfigurationPublicationClosed(state))
                return LifecycleClosed($"Endpoint selection policy cannot be updated while the client is {state}.");
            if (_cluster is null)
                return ModeConflict("Fixed-endpoint clients do not support endpoint-selection policy updates.");

            _cluster.UpdateEndpointSelector(selector);
            return SharpLinkRuntimeConfigurationUpdateResult.Success();
        }
    }
}

/// <summary>Structured expected-rejection paths for Client topology and telemetry runtime controls.</summary>
public static class SharpLinkClientTopologyRuntimeConfigurationExtensions
{
    /// <summary>Attempts to publish fixed-endpoint pool sizing without throwing for lifecycle or topology-mode rejection.</summary>
    public static SharpLinkRuntimeConfigurationUpdateResult TryUpdateFixedConnectionPoolSizing(
        this ISharpLinkClient client,
        int minConnections,
        int maxConnections)
    {
        ArgumentNullException.ThrowIfNull(client);
        SharpLinkConnectionPoolSizingExtensions.ValidateFixed(minConnections, maxConnections);
        return client is ISharpLinkClientConnectionPoolSizingControl runtime
            ? runtime.TryUpdateFixedConnectionPoolSizing(minConnections, maxConnections)
            : Unsupported(nameof(TryUpdateFixedConnectionPoolSizing));
    }

    /// <summary>Attempts to publish endpoint-cluster pool sizing without throwing for lifecycle or topology-mode rejection.</summary>
    public static SharpLinkRuntimeConfigurationUpdateResult TryUpdateClusterConnectionPoolSizing(
        this ISharpLinkClient client,
        int maxConnections,
        int maxConnectionsPerEndpoint)
    {
        ArgumentNullException.ThrowIfNull(client);
        SharpLinkConnectionPoolSizingExtensions.ValidateCluster(maxConnections, maxConnectionsPerEndpoint);
        return client is ISharpLinkClientConnectionPoolSizingControl runtime
            ? runtime.TryUpdateClusterConnectionPoolSizing(maxConnections, maxConnectionsPerEndpoint)
            : Unsupported(nameof(TryUpdateClusterConnectionPoolSizing));
    }

    /// <summary>Attempts to publish a built-in endpoint-selection strategy.</summary>
    public static SharpLinkRuntimeConfigurationUpdateResult TryUpdateLoadBalancing(
        this ISharpLinkClient client,
        SharpLinkLoadBalancingStrategy strategy)
        => GetRuntime(client) is { } runtime
            ? runtime.TryUpdateLoadBalancingCore(strategy)
            : Unsupported(nameof(TryUpdateLoadBalancing));

    /// <summary>Attempts to publish a custom endpoint selector.</summary>
    public static SharpLinkRuntimeConfigurationUpdateResult TryUpdateEndpointSelector(
        this ISharpLinkClient client,
        ISharpLinkEndpointSelector selector)
        => GetRuntime(client) is { } runtime
            ? runtime.TryUpdateEndpointSelectorCore(selector)
            : Unsupported(nameof(TryUpdateEndpointSelector));

    /// <summary>Attempts to publish the telemetry detail policy.</summary>
    public static SharpLinkRuntimeConfigurationUpdateResult TryUpdateTelemetryDetailPolicy(
        this ISharpLinkClient client,
        SharpLinkTelemetryDetailMode mode)
    {
        ArgumentNullException.ThrowIfNull(client);
        return SharpLinkTelemetryDetailExtensions.TryPublishTelemetryDetailPolicy(client, mode);
    }

    private static SharpLinkClient? GetRuntime(ISharpLinkClient client)
    {
        ArgumentNullException.ThrowIfNull(client);
        return client as SharpLinkClient;
    }

    private static SharpLinkRuntimeConfigurationUpdateResult Unsupported(string operation)
        => SharpLinkRuntimeConfigurationUpdateResult.Failure(
            SharpLinkRuntimeConfigurationUpdateFailureCode.UnsupportedByImplementation,
            $"This ISharpLinkClient implementation does not expose the structured runtime configuration operation '{operation}'.");
}
