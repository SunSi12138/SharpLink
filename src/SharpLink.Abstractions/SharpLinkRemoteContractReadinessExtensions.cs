using SharpLink.Abstractions.Capabilities;

namespace SharpLink.Abstractions;

/// <summary>Optional remote manifest barriers for clients or a selected coordinator slot.</summary>
public static class SharpLinkRemoteContractReadinessExtensions
{
    /// <summary>Observes an exact remote wire contract identity on the current ready sessions.</summary>
    /// <exception cref="NotSupportedException">The client does not provide this barrier.</exception>
    public static ValueTask WaitForRemoteContractAsync(
        this ISharpLinkClient client,
        long contractId,
        RpcHash128 rpcAssemblyHash,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        if (client is ISharpLinkRemoteContractReadiness capability)
            return capability.WaitForRemoteContractAsync(contractId, rpcAssemblyHash, cancellationToken);
        if (contractId == 0)
            throw new ArgumentOutOfRangeException(nameof(contractId), "A nonzero wire contract ID is required.");
        if (rpcAssemblyHash.IsEmpty)
            throw new ArgumentException("An exact nonempty RPC assembly hash is required.", nameof(rpcAssemblyHash));
        return ValueTask.FromException(new NotSupportedException("This client does not support remote contract readiness waits."));
    }

    /// <summary>Observes a specific remote wire contract replacement on the current ready sessions.</summary>
    /// <exception cref="NotSupportedException">The client does not provide this barrier.</exception>
    public static ValueTask WaitForRemoteContractAsync(
        this ISharpLinkClient client,
        long contractId,
        RpcHash128 rpcAssemblyHash,
        RpcHash128 previousRpcAssemblyHash,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        if (client is ISharpLinkRemoteContractReplacementReadiness capability)
            return capability.WaitForRemoteContractAsync(contractId, rpcAssemblyHash, previousRpcAssemblyHash, cancellationToken);
        return ValueTask.FromException(new NotSupportedException("This client does not support remote contract replacement waits."));
    }

    /// <summary>Observes an exact remote wire contract identity within a selected cluster slot.</summary>
    /// <exception cref="NotSupportedException">The client does not provide this barrier.</exception>
    public static ValueTask WaitForRemoteContractAsync(
        this ISharpLinkMultiClusterClient client,
        SharpLinkClusterKey cluster,
        long contractId,
        RpcHash128 rpcAssemblyHash,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        if (client is ISharpLinkClusterRemoteContractReadiness capability)
            return capability.WaitForRemoteContractAsync(cluster, contractId, rpcAssemblyHash, cancellationToken);
        return ValueTask.FromException(new NotSupportedException("This client does not support remote contract readiness waits."));
    }

    /// <summary>Observes a specific remote wire contract replacement within a selected cluster slot.</summary>
    /// <exception cref="NotSupportedException">The client does not provide this barrier.</exception>
    public static ValueTask WaitForRemoteContractAsync(
        this ISharpLinkMultiClusterClient client,
        SharpLinkClusterKey cluster,
        long contractId,
        RpcHash128 rpcAssemblyHash,
        RpcHash128 previousRpcAssemblyHash,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        if (client is ISharpLinkClusterRemoteContractReplacementReadiness capability)
            return capability.WaitForRemoteContractAsync(cluster, contractId, rpcAssemblyHash, previousRpcAssemblyHash, cancellationToken);
        return ValueTask.FromException(new NotSupportedException("This client does not support remote contract replacement waits."));
    }
}
