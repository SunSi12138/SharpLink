using SharpLink.Abstractions.Capabilities;

namespace SharpLink.Abstractions;

/// <summary>Endpoint topology observations on clients that provide them. Use the capability directly to detect support.</summary>
public static class SharpLinkClientTopologyReadinessExtensions
{
    /// <summary>Observes the current topology, without starting or waiting for connectivity.</summary>
    /// <exception cref="NotSupportedException">The client does not provide topology readiness.</exception>
    public static SharpLinkClientReadinessSnapshot GetReadinessSnapshot(this ISharpLinkClient client)
    {
        ArgumentNullException.ThrowIfNull(client);
        return client is ISharpLinkClientTopologyReadiness topology
            ? topology.GetReadinessSnapshot()
            : throw new NotSupportedException("This client does not expose endpoint readiness details.");
    }

    /// <summary>Starts or joins the existing connectivity operation and waits for the requested ready endpoint count.</summary>
    /// <remarks>This differs from waiting for RPC readiness of a previously started client; cancellation only affects this wait.</remarks>
    /// <exception cref="NotSupportedException">The client does not provide topology readiness.</exception>
    public static ValueTask<SharpLinkClientReadinessSnapshot> WaitForReadinessAsync(
        this ISharpLinkClient client,
        int minimumReadyEndpoints,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        if (client is ISharpLinkClientTopologyReadiness topology)
            return topology.WaitForReadinessAsync(minimumReadyEndpoints, cancellationToken);

        ArgumentOutOfRangeException.ThrowIfLessThan(minimumReadyEndpoints, 1);
        return ValueTask.FromException<SharpLinkClientReadinessSnapshot>(
            new NotSupportedException("This client does not support endpoint readiness waits."));
    }
}
