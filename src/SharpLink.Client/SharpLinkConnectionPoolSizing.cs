namespace SharpLink.Client;

/// <summary>Identifies which existing Client topology owns the published connection-capacity limits.</summary>
public enum SharpLinkConnectionPoolSizingKind : byte
{
    /// <summary>A fixed/single-endpoint connection pool with MinConnections and MaxConnections.</summary>
    FixedEndpoint = 0,

    /// <summary>A static or resolver-backed endpoint cluster with total and per-endpoint hard limits.</summary>
    EndpointCluster = 1
}

/// <summary>Describes the currently published Client connection-capacity generation.</summary>
public readonly record struct SharpLinkConnectionPoolSizingSnapshot(
    ulong Generation,
    SharpLinkConnectionPoolSizingKind Kind,
    int MinConnections,
    int MaxConnections,
    int MaxConnectionsPerEndpoint);

/// <summary>Optional live limits and snapshot for a client-owned connection pool.</summary>
public interface ISharpLinkClientConnectionPoolSizingControl
{
    /// <summary>Gets the active pool kind, immutable limits, and publication generation.</summary>
    SharpLinkConnectionPoolSizingSnapshot GetConnectionPoolSizingSnapshot();

    /// <summary>Attempts to replace the fixed pool's minimum target and hard maximum.</summary>
    SharpLinkRuntimeConfigurationUpdateResult UpdateFixedConnectionPoolSizing(int minConnections, int maxConnections);

    /// <summary>Attempts to replace the cluster pool's total and per-endpoint hard maximum.</summary>
    SharpLinkRuntimeConfigurationUpdateResult UpdateClusterConnectionPoolSizing(int maxConnections, int maxConnectionsPerEndpoint);
}

/// <summary>Runtime connection-capacity controls for <see cref="ISharpLinkClient"/>.</summary>
public static class SharpLinkConnectionPoolSizingExtensions
{
    /// <summary>Gets the currently published fixed or endpoint-cluster connection-capacity generation.</summary>
    public static SharpLinkConnectionPoolSizingSnapshot GetConnectionPoolSizingSnapshot(this ISharpLinkClient client)
    {
        ArgumentNullException.ThrowIfNull(client);
        return client is ISharpLinkClientConnectionPoolSizingControl runtime
            ? runtime.GetConnectionPoolSizingSnapshot()
            : throw new NotSupportedException(
                "This ISharpLinkClient implementation does not expose runtime connection-pool sizing.");
    }

    internal static void ValidateFixed(int minConnections, int maxConnections)
    {
        if (minConnections is < 1 or > SharpLinkConnectionPoolOptions.MaximumConnections)
            throw new ArgumentOutOfRangeException(nameof(minConnections));
        if (maxConnections is < 1 or > SharpLinkConnectionPoolOptions.MaximumConnections)
            throw new ArgumentOutOfRangeException(nameof(maxConnections));
        if (maxConnections < minConnections)
            throw new ArgumentException("maxConnections cannot be smaller than minConnections.", nameof(maxConnections));
    }

    internal static void ValidateCluster(int maxConnections, int maxConnectionsPerEndpoint)
    {
        if (maxConnections is < 1 or > SharpLinkConnectionPoolOptions.MaximumConnections)
            throw new ArgumentOutOfRangeException(nameof(maxConnections));
        if (maxConnectionsPerEndpoint < 1 || maxConnectionsPerEndpoint > maxConnections)
            throw new ArgumentOutOfRangeException(nameof(maxConnectionsPerEndpoint));
    }
}
