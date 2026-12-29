namespace SharpLink.Abstractions;

/// <summary>Owns the SharpLink client runtime, remote connections, and generated contract proxies.</summary>
public interface ISharpLinkClient : ISharpLinkAssemblyRegistry, IAsyncDisposable
{
    /// <summary>Gets the typed interceptor registry for this Client instance.</summary>
    /// <remarks>Use <c>TryGetTypedInterceptors</c> to discover capability before reading the registry.</remarks>
    SharpLinkInterceptorRegistry TypedInterceptors
        => this.TryGetTypedInterceptors(out var registry)
            ? registry
            : throw new NotSupportedException("This Client does not expose a typed interceptor registry.");

    /// <summary>Gets the lifecycle of the local client runtime.</summary>
    SharpLinkClientLifecycleState LifecycleState { get; }

    /// <summary>Gets current remote-call readiness independently of the local lifecycle.</summary>
    SharpLinkReadinessState Readiness { get; }

    /// <summary>Gets current connectivity state of this client's configured cluster.</summary>
    SharpLinkClusterState ClusterState { get; }

    /// <summary>Gets the currently published immutable reconnect policy.</summary>
    SharpLinkReconnectPolicy GetReconnectPolicy()
        => throw new NotSupportedException(
            "This ISharpLinkClient implementation does not expose runtime reconnect policy state.");

    /// <summary>Gets the currently published heartbeat scheduling and liveness configuration.</summary>
    SharpLinkHeartbeatConfigurationSnapshot GetHeartbeatConfigurationSnapshot()
        => throw new NotSupportedException(
            "This ISharpLinkClient implementation does not expose runtime heartbeat configuration state.");

    /// <summary>
    /// Gets the currently published client-wide request-timeout fallback generation.
    /// Method-level timeout policy and inherited deadlines can still impose a different effective call lifetime.
    /// </summary>
    SharpLinkRequestTimeoutPolicySnapshot GetRequestTimeoutPolicySnapshot()
        => throw new NotSupportedException(
            "This ISharpLinkClient implementation does not expose runtime request-timeout policy state.");

    /// <summary>Gets the currently published retry-policy generation.</summary>
    SharpLinkRetryPolicySnapshot GetRetryPolicySnapshot()
        => throw new NotSupportedException(
            "This ISharpLinkClient implementation does not expose runtime retry policy state.");

    /// <summary>Gets the currently published endpoint-admission generation and mode.</summary>
    SharpLinkEndpointAdmissionPolicySnapshot GetEndpointAdmissionPolicySnapshot()
        => throw new NotSupportedException(
            "This ISharpLinkClient implementation does not expose runtime endpoint admission policy state.");

    /// <summary>Gets the currently published built-in endpoint circuit-breaker configuration.</summary>
    SharpLinkCircuitBreakerPolicySnapshot GetCircuitBreakerPolicySnapshot()
        => throw new NotSupportedException(
            "This ISharpLinkClient implementation does not expose runtime circuit-breaker state.");

    /// <summary>
    /// Starts locally owned client supervisors and returns without waiting for remote readiness.
    /// </summary>
    /// <param name="cancellationToken">Cancels only this caller's wait for the shared start operation.</param>
    ValueTask StartAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Runs or joins the explicit connection attempt and completes after a usable remote connection exists.
    /// Establishing a connection does not define <see cref="LifecycleState"/>.
    /// </summary>
    /// <param name="cancellationToken">
    /// Cancels only this caller's wait; the shared client-owned connection attempt continues.
    /// </param>
    /// <exception cref="SharpLinkException">The transport or handshake failed.</exception>
    ValueTask ConnectAsync(CancellationToken cancellationToken = default);

    /// <summary>Waits until this client's configured cluster has a usable remote connection.</summary>
    /// <param name="cancellationToken">Cancels only this caller's readiness wait.</param>
    ValueTask WaitForReadyAsync(CancellationToken cancellationToken = default);

    /// <summary>Waits for an independently requested shutdown to finish without initiating shutdown itself.</summary>
    /// <param name="cancellationToken">Cancels only this caller's wait.</param>
    Task WaitForShutdownAsync(CancellationToken cancellationToken = default);

    /// <summary>Stops reconnecting, fails pending work, and releases all owned resources.</summary>
    /// <param name="cancellationToken">Cancels only this caller's wait for the shared stop operation.</param>
    ValueTask StopAsync(CancellationToken cancellationToken = default);

    /// <summary>Queries the selected ready connection using the protocol health control frame.</summary>
    /// <param name="cancellationToken">Cancels the local health request.</param>
    /// <returns>The remote server readiness state.</returns>
    ValueTask<SharpLinkHealthCheckResult> CheckHealthAsync(
        CancellationToken cancellationToken = default);

    /// <summary>Creates a local generated proxy without connecting or preparing a remote route.</summary>
    /// <remarks>The first remote call prepares its route automatically unless explicit preparation is required.</remarks>
    /// <param name="options">Metadata to attach to the proxy's calls.</param>
    /// <typeparam name="TContract">The registered RPC contract interface.</typeparam>
    RpcProxy<TContract> CreateProxy<TContract>(RpcProxyOptions? options = null) where TContract : IService
        => PreparedClientCapabilities.Proxy(this).CreateProxy<TContract>(options);

    /// <summary>Creates a generated service that automatically binds its first remote call.</summary>
    TContract GetProxy<TContract>() where TContract : IService => CreateProxy<TContract>().Service;

    /// <summary>Waits for the registered contracts to become available and prepares their routes within one timeout.</summary>
    /// <remarks>
    /// Rechecks the group's local registrations, advertisements on every ready connection and
    /// a live pinned route per contract before returning. Changes during the wait use the original
    /// timeout. Canceling the wait leaves shared binding operations running for other callers.
    /// </remarks>
    ValueTask WaitForContractsReadyAsync(IReadOnlyList<Type> contracts, TimeSpan timeout,
        CancellationToken cancellationToken = default)
        => ValueTask.FromException(new NotSupportedException("This client does not support contract readiness."));
}
