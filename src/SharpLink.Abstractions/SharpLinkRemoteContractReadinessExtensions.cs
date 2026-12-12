namespace SharpLink.Abstractions;

/// <summary>Observes an exact remote wire contract identity on the current ready sessions. This is not proxy preparation.</summary>
public interface ISharpLinkRemoteContractReadiness
{
    /// <summary>
    /// Starts or joins connectivity and waits until every currently Ready connection advertises
    /// the requested wire contract with the exact assembly hash, with at least one Ready connection.
    /// </summary>
    /// <remarks>
    /// A missing contract waits for manifest propagation; an advertised different hash fails closed
    /// immediately. This is a point-in-time observation, not a lease: reconnect, replacement or
    /// unregister can change availability before a subsequent prepared call. Manifest generations
    /// are ordered within each connection, never across connections. The wait does not acquire a
    /// proxy or retain a contract Type/Assembly and does not retry RPC payloads. Cancellation affects
    /// only this wait. Implementations must advertise this optional capability explicitly.
    /// </remarks>
    /// <param name="contractId">The generated wire contract identifier.</param>
    /// <param name="rpcAssemblyHash">The exact, nonempty generated RPC assembly identity.</param>
    /// <param name="cancellationToken">Cancels only this caller's wait.</param>
    /// <exception cref="ArgumentException"><paramref name="rpcAssemblyHash"/> is empty.</exception>
    /// <exception cref="OperationCanceledException">The caller canceled this wait.</exception>
    /// <exception cref="SharpLinkException">
    /// An advertised identity differs, connectivity faults, or the client starts stopping.
    /// </exception>
    ValueTask WaitForRemoteContractAsync(
        long contractId,
        RpcHash128 rpcAssemblyHash,
        CancellationToken cancellationToken = default);
}

/// <summary>Observes a specific remote wire contract replacement on the current ready sessions. This is not proxy preparation.</summary>
public interface ISharpLinkRemoteContractReplacementReadiness
{
    /// <summary>Waits for an explicitly declared wire identity replacement on every Ready connection.</summary>
    /// <remarks>
    /// Only a missing contract or the exact caller-supplied previous hash may remain pending.
    /// Any third hash fails closed immediately. A matching target hash completes even if it equals
    /// the previous hash; this API observes wire compatibility, not registry or implementation
    /// generation. All other lifecycle and point-in-time semantics match the ordinary barrier.
    /// </remarks>
    /// <param name="contractId">The nonzero generated wire contract identifier.</param>
    /// <param name="rpcAssemblyHash">The exact nonempty target assembly identity.</param>
    /// <param name="previousRpcAssemblyHash">The exact nonempty identity being replaced.</param>
    /// <param name="cancellationToken">Cancels only this caller's wait.</param>
    ValueTask WaitForRemoteContractAsync(
        long contractId,
        RpcHash128 rpcAssemblyHash,
        RpcHash128 previousRpcAssemblyHash,
        CancellationToken cancellationToken = default);
}

/// <summary>Observes an exact remote wire contract identity within a selected cluster slot. This is not proxy preparation.</summary>
public interface ISharpLinkClusterRemoteContractReadiness
{
    /// <summary>Waits for the exact wire contract on every Ready connection of one configured cluster.</summary>
    /// <remarks>
    /// Delegates to the selected child client's remote contract barrier. It does not wait for
    /// other clusters, acquire a proxy, or change contract routing. The observation is not a lease;
    /// removal stops the selected child and terminates its pending waits. A later cluster added
    /// under the same key is a different lifetime and is not joined by this wait.
    /// </remarks>
    /// <param name="cluster">The configured cluster to observe.</param>
    /// <param name="contractId">The generated wire contract identifier.</param>
    /// <param name="rpcAssemblyHash">The exact nonempty generated RPC assembly identity.</param>
    /// <param name="cancellationToken">Cancels only this caller's wait.</param>
    ValueTask WaitForRemoteContractAsync(
        SharpLinkClusterKey cluster,
        long contractId,
        RpcHash128 rpcAssemblyHash,
        CancellationToken cancellationToken = default);
}

/// <summary>Observes a specific remote wire contract replacement within a selected cluster slot. This is not proxy preparation.</summary>
public interface ISharpLinkClusterRemoteContractReplacementReadiness
{
    /// <summary>Waits for an explicitly declared wire identity replacement in one configured cluster.</summary>
    /// <remarks>
    /// The selected child permits only the exact previous identity to wait for propagation and
    /// rejects any third identity. A successful observation does not acknowledge implementation
    /// generation or lease future availability. Cluster removal terminates that child's waits.
    /// </remarks>
    /// <param name="cluster">The configured cluster to observe.</param>
    /// <param name="contractId">The nonzero generated wire contract identifier.</param>
    /// <param name="rpcAssemblyHash">The exact nonempty target assembly identity.</param>
    /// <param name="previousRpcAssemblyHash">The exact nonempty identity being replaced.</param>
    /// <param name="cancellationToken">Cancels only this caller's wait.</param>
    ValueTask WaitForRemoteContractAsync(
        SharpLinkClusterKey cluster,
        long contractId,
        RpcHash128 rpcAssemblyHash,
        RpcHash128 previousRpcAssemblyHash,
        CancellationToken cancellationToken = default);
}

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
