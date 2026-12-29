namespace SharpLink.Abstractions;

/// <summary>Options captured when a local RPC proxy is created.</summary>
public sealed class RpcProxyOptions
{
    /// <summary>Gets metadata to attach to calls made by this proxy.</summary>
    public SharpLinkMetadata? Metadata { get; init; }

    /// <summary>Rejects a remote call when no prepared route is available instead of binding on demand.</summary>
    /// <remarks>Defaults to false. A strict proxy skips implicit binding of its contract on future
    /// connections. Explicit builder declarations still apply. Proxies of the same local registration
    /// and selection mode share preparation results.</remarks>
    public bool RequireExplicitPreparation { get; init; }

    /// <summary>Allows an unsent call to wait for a replacement connection during reconnect.</summary>
    /// <remarks>Defaults to false. Requires automatic binding. The wait and binding share the
    /// original call deadline, or a five-second preparation budget for calls without a deadline.
    /// This option neither starts the client nor replays a dispatched call.</remarks>
    public bool WaitForReconnect { get; init; }

    /// <summary>Prepares the current Ready Sessions of the client and balances calls only among them.</summary>
    /// <remarks>Leaving this option off pins one Session. A missing or retired selection binds on demand by default.</remarks>
    public bool BalancePreparedEndpoints { get; init; }

    /// <summary>After successful preparation, prepares new Ready connections in the background.</summary>
    /// <remarks>Defaults to false and requires <see cref="BalancePreparedEndpoints"/>. Balanced proxies and
    /// channels share this opt-in for the lifetime of the local contract registration on this client.
    /// Calls continue using the last successfully published routes until preparation succeeds.</remarks>
    public bool AutoPrepareNewConnections { get; init; }
}

/// <summary>A generated service and the explicit preparation for its own calls.</summary>
public sealed class RpcProxy<TContract> where TContract : IService
{
    private readonly IRpcContractChannel _channel;

    internal IRpcContractChannel Channel => _channel;

    internal RpcProxy(TContract service, IRpcContractChannel channel)
    {
        Service = service;
        _channel = channel;
    }

    /// <summary>Gets the service that uses this proxy's prepared route.</summary>
    public TContract Service { get; }

    /// <summary>Prepares this proxy's selected Ready Session or endpoint cohort within a finite timeout.</summary>
    /// <remarks>Each physical session has a bounded binding table. Unloading a local contract alone
    /// does not close its remote binding; the session can retain it for coordinated redeployment.</remarks>
    /// <param name="timeout">The maximum time to wait for preparation.</param>
    /// <param name="cancellationToken">Cancels this caller's preparation wait.</param>
    /// <exception cref="SharpLinkException">Exceeding a binding slot, method route, frame size or send queue limit returns
    /// <see cref="SharpLinkErrorCode.ResourceExhausted"/> with
    /// <see cref="SharpLinkErrorDetails.ResourceExhausted.PreparedBindingCapacity"/>.</exception>
    public ValueTask PrepareAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
        => _channel.PrepareAsync(timeout, cancellationToken);
}
