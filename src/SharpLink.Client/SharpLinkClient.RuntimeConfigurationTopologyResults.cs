namespace SharpLink.Client;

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
    {
        ArgumentNullException.ThrowIfNull(client);
        if (!Enum.IsDefined(strategy))
            throw new ArgumentOutOfRangeException(nameof(strategy));
        return client is ISharpLinkClientEndpointSelectionControl runtime
            ? runtime.TryUpdateLoadBalancing(strategy)
            : Unsupported(nameof(TryUpdateLoadBalancing));
    }

    /// <summary>Attempts to publish a custom endpoint selector.</summary>
    public static SharpLinkRuntimeConfigurationUpdateResult TryUpdateEndpointSelector(
        this ISharpLinkClient client,
        ISharpLinkEndpointSelector selector)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(selector);
        return client is ISharpLinkClientEndpointSelectionControl runtime
            ? runtime.TryUpdateEndpointSelector(selector)
            : Unsupported(nameof(TryUpdateEndpointSelector));
    }

    /// <summary>Attempts to publish the telemetry detail policy.</summary>
    public static SharpLinkRuntimeConfigurationUpdateResult TryUpdateTelemetryDetailPolicy(
        this ISharpLinkClient client,
        SharpLinkTelemetryDetailMode mode)
    {
        ArgumentNullException.ThrowIfNull(client);
        return SharpLinkTelemetryDetailExtensions.TryPublishTelemetryDetailPolicy(client, mode);
    }

    private static SharpLinkRuntimeConfigurationUpdateResult Unsupported(string operation)
        => SharpLinkRuntimeConfigurationUpdateResult.Failure(
            SharpLinkRuntimeConfigurationUpdateFailureCode.UnsupportedByImplementation,
            $"This ISharpLinkClient implementation does not expose the structured runtime configuration operation '{operation}'.");
}
