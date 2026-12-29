namespace SharpLink.Client;

internal sealed partial class SharpLinkClient
{
    private const int ContractPrepareWaiterLimit = 64;
    private int _contractPrepareWaiters;

    internal int ContractPrepareWaitersForDiagnostics => Volatile.Read(ref _contractPrepareWaiters);

    private void ReserveContractPrepareWaiter()
    {
        var observed = Volatile.Read(ref _contractPrepareWaiters);
        while (observed < ContractPrepareWaiterLimit)
        {
            var current = Interlocked.CompareExchange(ref _contractPrepareWaiters, observed + 1, observed);
            if (current == observed)
                return;
            observed = current;
        }
        throw new SharpLinkException(SharpLinkErrorCode.ResourceExhausted, "The private Prepare waiter limit is reached.");
    }

    private void ReturnContractPrepareWaiter() => Interlocked.Decrement(ref _contractPrepareWaiters);

    internal async Task<WireVersionInventorySnapshot> QueryRemoteVersionInventoryCoreAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var connection = RequireSingleVersionConnection();
        var snapshot = await QueryRemoteVersionInventoryOnAsync(connection, cancellationToken).ConfigureAwait(false);
        if (!ReferenceEquals(RequireSingleVersionConnection(), connection))
            throw PreparedBindingSite.Unavailable();
        return snapshot;
    }

    internal async ValueTask<SharpLinkVersionInventory> QueryVersionConnectionAsync(
        SharpLinkVersionConnection selector, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var connection = RequireVersionConnection(selector);
        var snapshot = await QueryRemoteVersionInventoryOnAsync(connection, cancellationToken).ConfigureAwait(false);
        if (!IsPreparationConnectionCurrent(connection))
            throw PreparedBindingSite.Unavailable();
        return snapshot.ToVersionInventory(remote: true);
    }

    private static async Task<WireVersionInventorySnapshot> QueryRemoteVersionInventoryOnAsync(
        ClientConnection connection, CancellationToken cancellationToken)
    {
        var snapshot = await connection.Session.QueryVersionInventoryCoreAsync(cancellationToken).ConfigureAwait(false);
        if (snapshot.Status != WireVersionInventoryStatus.Current)
            throw new SharpLinkException(snapshot.Status == WireVersionInventoryStatus.CapacityExceeded
                ? SharpLinkErrorCode.ResourceExhausted : SharpLinkErrorCode.Unavailable,
                $"Private inventory outcome: {snapshot.Status}.");
        return snapshot;
    }

    internal IReadOnlyList<SharpLinkVersionConnection> ReadVersionConnections()
    {
        var ready = CaptureVersionConnections();
        var selectors = new List<SharpLinkVersionConnection>(ready.Length);
        foreach (var connection in ready)
        {
            if (!IsPreparationConnectionCurrent(connection))
                continue;
            selectors.Add(new(connection, connection.EndpointId ?? _fixedEndpoint?.Id,
                connection.Session.ReadObservedVersionSession()));
        }
        return selectors.AsReadOnly();
    }

    private ClientConnection RequireVersionConnection(SharpLinkVersionConnection selector)
    {
        ArgumentNullException.ThrowIfNull(selector);
        if (!selector.TryGetConnection(out var connection) || !IsPreparationConnectionCurrent(connection))
            throw PreparedBindingSite.Unavailable();
        return connection;
    }

    private ClientConnection RequireVersionConnection(SharpLinkVersionSession peer)
    {
        var authority = new VersionSessionAuthority(peer.ServerInstanceId, peer.ServerRegistryEpoch, peer.PhysicalSessionId);
        ClientConnection? match = null;
        foreach (var connection in CaptureVersionConnections())
        {
            if (!connection.Session.HasVersionSessionAuthority(authority) || !IsPreparationConnectionCurrent(connection))
                continue;
            if (match is not null)
                throw new SharpLinkException(SharpLinkErrorCode.FailedPrecondition,
                    "The observed version session does not select a unique current connection.");
            match = connection;
        }
        return match ?? throw PreparedBindingSite.Unavailable();
    }

    private ClientConnection[] CaptureVersionConnections()
    {
        var ready = CaptureReadyPreparationConnections();
        if (ready.Length > ContractPreparation.MaximumCohortSize)
            throw new SharpLinkException(SharpLinkErrorCode.ResourceExhausted, "Too many Ready connections for version coordination.");
        return ready;
    }

    private static SharpLinkException CreatePreparedBindingCapacityError(RpcSession session, int methodCount)
    {
        // Full carries no reason on the wire. Report locally provable limits
        // without inferring the server's slot occupancy or configured quota.
        var bytes = ContractBindingWire.AckBytes + (long)ContractBindingWire.MethodRouteBytes * methodCount;
        var message = methodCount > ContractBindingWire.MaxMethodRoutes
            ? $"The local contract declares {methodCount} methods, exceeding the BindAck limit of " +
                $"{ContractBindingWire.MaxMethodRoutes} routes."
            : bytes > session.NegotiatedMaxFramePayloadBytes
                ? $"A BindAck for {methodCount} methods requires {bytes} bytes, exceeding the negotiated " +
                    $"frame payload limit of {session.NegotiatedMaxFramePayloadBytes} bytes."
                : "The server could not grant this binding. Check binding slots, method route capacity, " +
                    "the BindAck frame limit and the server send queue.";
        return SharpLinkResourceExhaustion.Create(SharpLinkResourceExhaustion.PreparedBindingCapacity, message);
    }

    internal Task<bool> ReleasePreparedContractAsync(long contract, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return RequireSingleVersionConnection().Session.ReleasePreparedBindingAsync(contract, ct);
    }

    private ClientConnection RequireSingleVersionConnection()
    {
        var ready = CaptureReadyPreparationConnections();
        if (ready.Length != 1 || !IsPreparationConnectionCurrent(ready[0]))
            throw new SharpLinkException(SharpLinkErrorCode.Unavailable,
                "This operation requires exactly one ready connection.");
        return ready[0];
    }

    private bool TryGetPreparationClusterCandidate(ClientConnection connection, out SharpLinkEndpointCandidate candidate)
    {
        candidate = default;
        // Retirement closes each exact connection's gate before it is released from topology.
        return _cluster is { } cluster && cluster.TryGetEndpointCandidate(connection, out candidate) &&
            connection.CanAcceptCalls;
    }

    private ClientConnection[] CaptureReadyPreparationConnections() =>
        _cluster?.CaptureReadyConnections() ?? Volatile.Read(ref _readyConnections);

    private ClientConnection SelectPreparationConnection()
    {
        if (_cluster is { } cluster)
            return cluster.GetReadyConnection(method: null, retrySelection: default, attemptOutcome: null, reserveCall: false)!;

        foreach (var candidate in Volatile.Read(ref _readyConnections))
            if (candidate.CanAcceptCalls)
                return candidate;

        throw PreparedBindingSite.Unavailable();
    }

    private bool IsPreparationConnectionCurrent(ClientConnection connection) =>
        _cluster is null
            ? connection.CanAcceptCalls && Array.IndexOf(Volatile.Read(ref _readyConnections), connection) >= 0
            : TryGetPreparationClusterCandidate(connection, out _);

    private static void RequirePreparedRpcShape(in RpcMethodDescriptor method)
    {
        var supported = method.Kind switch
        {
            RpcMethodKind.Unary or RpcMethodKind.ServerStreaming => !method.HasClientStreams,
            RpcMethodKind.OneWay => method.HasClientStreams
                ? method.ClientStreamCount is > 0 and <= ContractBindingWire.OneWayInputLimit
                : method.ClientStreamCount == 0,
            RpcMethodKind.ClientStreaming or RpcMethodKind.DuplexStreaming =>
                method.HasClientStreams && method.ClientStreamCount > 0,
            _ => false
        };
        if (!supported)
            throw new SharpLinkException(SharpLinkErrorCode.Unimplemented,
                "This private checkpoint does not support that bound RPC shape.");
    }
}
