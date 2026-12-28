namespace SharpLink.Client;

/// <summary>Structured expected-rejection paths for Client topology runtime controls.</summary>
public static class SharpLinkClientTopologyRuntimeConfigurationExtensions
{
    /// <summary>Attempts to publish fixed-endpoint pool sizing without throwing for lifecycle or topology-mode rejection.</summary>
    public static SharpLinkRuntimeConfigurationUpdateResult UpdateFixedConnectionPoolSizing(
        this ISharpLinkClient client,
        int minConnections,
        int maxConnections)
    {
        ArgumentNullException.ThrowIfNull(client);
        SharpLinkConnectionPoolSizingExtensions.ValidateFixed(minConnections, maxConnections);
        return client is ISharpLinkClientConnectionPoolSizingControl runtime
            ? runtime.UpdateFixedConnectionPoolSizing(minConnections, maxConnections)
            : Unsupported(nameof(UpdateFixedConnectionPoolSizing));
    }

    /// <summary>Attempts to publish endpoint-cluster pool sizing without throwing for lifecycle or topology-mode rejection.</summary>
    public static SharpLinkRuntimeConfigurationUpdateResult UpdateClusterConnectionPoolSizing(
        this ISharpLinkClient client,
        int maxConnections,
        int maxConnectionsPerEndpoint)
    {
        ArgumentNullException.ThrowIfNull(client);
        SharpLinkConnectionPoolSizingExtensions.ValidateCluster(maxConnections, maxConnectionsPerEndpoint);
        return client is ISharpLinkClientConnectionPoolSizingControl runtime
            ? runtime.UpdateClusterConnectionPoolSizing(maxConnections, maxConnectionsPerEndpoint)
            : Unsupported(nameof(UpdateClusterConnectionPoolSizing));
    }

    /// <summary>Attempts to publish a built-in endpoint-selection strategy.</summary>
    public static SharpLinkRuntimeConfigurationUpdateResult UpdateLoadBalancing(
        this ISharpLinkClient client,
        SharpLinkLoadBalancingStrategy strategy)
    {
        ArgumentNullException.ThrowIfNull(client);
        if (!Enum.IsDefined(strategy))
            throw new ArgumentOutOfRangeException(nameof(strategy));
        return client is ISharpLinkClientEndpointSelectionControl runtime
            ? runtime.UpdateLoadBalancing(strategy)
            : Unsupported(nameof(UpdateLoadBalancing));
    }

    /// <summary>Attempts to publish a custom endpoint selector.</summary>
    public static SharpLinkRuntimeConfigurationUpdateResult UpdateEndpointSelector(
        this ISharpLinkClient client,
        ISharpLinkEndpointSelector selector)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(selector);
        return client is ISharpLinkClientEndpointSelectionControl runtime
            ? runtime.UpdateEndpointSelector(selector)
            : Unsupported(nameof(UpdateEndpointSelector));
    }

    private static SharpLinkRuntimeConfigurationUpdateResult Unsupported(string operation)
        => SharpLinkRuntimeConfigurationUpdateResult.Failure(
            SharpLinkRuntimeConfigurationUpdateFailureCode.UnsupportedByImplementation,
            $"This ISharpLinkClient implementation does not expose the structured runtime configuration operation '{operation}'.");
}
