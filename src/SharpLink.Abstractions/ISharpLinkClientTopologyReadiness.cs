namespace SharpLink.Abstractions.Capabilities;

/// <summary>Optional observation of a client's active endpoint topology. This is not local startup or RPC readiness.</summary>
public interface ISharpLinkClientTopologyReadiness
{
    /// <summary>
    /// Gets an immutable point-in-time observation of the active endpoint topology without waiting,
    /// locking, or traversing endpoint collections.
    /// </summary>
    /// <returns>The latest published topology readiness snapshot.</returns>
    SharpLinkClientReadinessSnapshot GetReadinessSnapshot();

    /// <summary>
    /// Starts or joins the topology's existing connectivity lifecycle when necessary, then waits
    /// until a point-in-time Ready-state observation contains at least the requested number of ready
    /// endpoints. A successful result is not a lease or a guarantee that topology readiness will be
    /// retained after the method returns. The wait does not raise the configured convergence target.
    /// </summary>
    /// <param name="minimumReadyEndpoints">The minimum number of active ready endpoints to observe.</param>
    /// <param name="cancellationToken">Cancels only this caller's wait.</param>
    /// <returns>The snapshot that satisfied the requested threshold.</returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="minimumReadyEndpoints"/> is less than one or exceeds this topology's configured
    /// readiness limit.
    /// </exception>
    /// <exception cref="OperationCanceledException">
    /// <paramref name="cancellationToken"/> was canceled. The Client-owned connectivity lifecycle continues.
    /// </exception>
    /// <exception cref="SharpLinkException">
    /// The joined initial connectivity attempt failed, the observed attempt entered Faulted, or the
    /// Client began draining or stopped.
    /// </exception>
    ValueTask<SharpLinkClientReadinessSnapshot> WaitForReadinessAsync(
        int minimumReadyEndpoints,
        CancellationToken cancellationToken = default);
}
