using System.Reflection;

namespace SharpLink.Abstractions;

/// <summary>
/// Coordinates isolated SharpLink clients and routes a contract once while its proxy is created.
/// Subsequent RPC calls execute directly through the selected child client.
/// </summary>
public interface ISharpLinkMultiClusterClient : IAsyncDisposable
{
    /// <summary>Gets the lifecycle of the local multi-cluster coordinator.</summary>
    SharpLinkClientLifecycleState LifecycleState { get; }

    /// <summary>Gets aggregate readiness across the currently configured cluster slots.</summary>
    SharpLinkReadinessState Readiness { get; }

    /// <summary>Starts the local coordinator and child runtimes without waiting for remote readiness.</summary>
    /// <param name="cancellationToken">Cancels only this caller's wait for the shared start operation.</param>
    ValueTask StartAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Runs or joins the all-required-slots connection operation.
    /// Establishing a connection does not define <see cref="LifecycleState"/>.
    /// </summary>
    /// <param name="cancellationToken">Cancels only this caller's wait for the shared connection operation.</param>
    ValueTask ConnectAsync(CancellationToken cancellationToken = default);

    /// <summary>Waits until every currently configured cluster slot is ready.</summary>
    /// <param name="cancellationToken">Cancels only this caller's readiness wait.</param>
    ValueTask WaitForReadyAsync(CancellationToken cancellationToken = default);

    /// <summary>Waits until one specified cluster slot is ready.</summary>
    /// <param name="cluster">The configured cluster to observe.</param>
    /// <param name="cancellationToken">Cancels only this caller's readiness wait.</param>
    ValueTask WaitForReadyAsync(
        SharpLinkClusterKey cluster,
        CancellationToken cancellationToken = default);

    /// <summary>Waits for independently requested coordinator shutdown without initiating it.</summary>
    /// <param name="cancellationToken">Cancels only this caller's wait.</param>
    Task WaitForShutdownAsync(CancellationToken cancellationToken = default);

    /// <summary>Stops every cluster slot and releases coordinator-owned state.</summary>
    ValueTask StopAsync(CancellationToken cancellationToken = default);

    /// <summary>Creates a local proxy on the child currently routed for the contract.</summary>
    /// <remarks>Preparing or calling the returned proxy never moves it to a replacement child.</remarks>
    RpcProxy<TContract> CreateProxy<TContract>(RpcProxyOptions? options = null) where TContract : IService
        => throw new NotSupportedException("This multi-cluster client does not support prepared RPC proxies.");

    /// <summary>Attempts to capture the current status values for a configured cluster slot.</summary>
    /// <remarks>
    /// Built-in SharpLink coordinators return <see langword="false"/> for a valid cluster key that is not currently
    /// configured, including one concurrently removed before the lookup. Invalid or default keys remain programmer
    /// errors and throw <see cref="ArgumentException"/>. Implementations must distinguish an absent slot from an invalid key.
    /// </remarks>
    /// <param name="cluster">The cluster key to query.</param>
    /// <param name="status">Receives the status snapshot when the cluster is present; otherwise the default value.</param>
    /// <returns><see langword="true"/> when the cluster is currently configured; otherwise <see langword="false"/>.</returns>
    /// <exception cref="ArgumentException"><paramref name="cluster"/> is the default or otherwise invalid.</exception>
    bool TryGetClusterStatus(SharpLinkClusterKey cluster, out SharpLinkClusterStatusSnapshot status);

    /// <summary>Gets the connectivity state of one configured cluster runtime.</summary>
    SharpLinkClusterState GetClusterRuntimeState(SharpLinkClusterKey cluster);

    /// <summary>Gets the readiness of one configured cluster slot.</summary>
    SharpLinkReadinessState GetClusterReadiness(SharpLinkClusterKey cluster);

    /// <summary>Runs a health check only against the specified cluster slot.</summary>
    ValueTask<SharpLinkHealthCheckResult> CheckHealthAsync(
        SharpLinkClusterKey cluster,
        CancellationToken cancellationToken = default);

    /// <summary>Registers an assembly's generated artifacts in the specified cluster slot.</summary>
    SharpLinkAssemblyRegistrationResult RegisterAssembly(SharpLinkClusterKey cluster, Assembly assembly);

    /// <summary>Drains and unregisters an assembly from its specified cluster slot.</summary>
    ValueTask<SharpLinkAssemblyUnregisterResult> UnregisterAssemblyAsync(
        SharpLinkClusterKey cluster,
        Assembly assembly,
        TimeSpan gracefulTimeout,
        CancellationToken cancellationToken = default);

    /// <summary>Replaces an assembly registration inside its specified cluster slot.</summary>
    ValueTask<SharpLinkAssemblyReplacementResult> ReplaceAssemblyAsync(
        SharpLinkClusterKey cluster,
        Assembly oldAssembly,
        Assembly newAssembly,
        TimeSpan gracefulTimeout,
        CancellationToken cancellationToken = default);
}
