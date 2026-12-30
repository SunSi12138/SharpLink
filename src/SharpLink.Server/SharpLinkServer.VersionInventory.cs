namespace SharpLink.Server;

internal sealed partial class SharpLinkServer
{
    // Sample application clocks before taking the registry gate. The default
    // system comparison stays at the original point inside the critical section.
    private DateTimeOffset? SampleVersionAuthenticationTime()
        => ReferenceEquals(_runtimeContext.TimeProvider, TimeProvider.System)
            ? null : SharpLinkAuthenticationContext.GetComparisonInstant(_runtimeContext.TimeProvider);

    private VersionSessionAuthority ReadVersionSessionAuthority(ServerConnectionState connection)
        => new(_desiredSessionServerInstanceId, _bindingRegistryEpoch, connection.VersionSessionIdentity);

    internal SharpLinkVersionInventory ReadLocalVersionInventory()
        => CaptureServerVersionInventory(default, int.MaxValue, peer: null, authenticated: false)
            .ToVersionInventory(remote: false);

    internal IReadOnlyList<SharpLinkVersionSession> ReadVersionPeers()
    {
        var peers = new List<SharpLinkVersionSession>();
        foreach (var (_, connection) in _connectionRegistry.EnumerateActiveEntries())
            if (IsVersionPeerReady(connection))
                peers.Add(WireVersionInventorySnapshot.ToVersionSession(ReadVersionSessionAuthority(connection)));
        return peers.AsReadOnly();
    }

    internal async ValueTask<SharpLinkVersionInventory> QueryVersionPeerAsync(
        SharpLinkVersionSession peer, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var connection = RequireReadyVersionPeer(peer);
        var snapshot = await QueryClientVersionInventoryCoreAsync(connection, cancellationToken).ConfigureAwait(false);
        if (!IsVersionPeerReady(connection))
            throw VersionPeerUnavailable();
        return snapshot.ToVersionInventory(remote: true);
    }

    private ServerConnectionState RequireReadyVersionPeer(SharpLinkVersionSession peer)
    {
        foreach (var (_, connection) in _connectionRegistry.EnumerateActiveEntries())
            if (peer == WireVersionInventorySnapshot.ToVersionSession(ReadVersionSessionAuthority(connection)) &&
                IsVersionPeerReady(connection))
                return connection;
        throw VersionPeerUnavailable();
    }

    private static SharpLinkException VersionPeerUnavailable()
        => new(SharpLinkErrorCode.Unavailable, "The selected version peer is no longer Ready.");

    private bool IsVersionPeerReady(ServerConnectionState connection)
        => CurrentState == ServerState.Running && connection.Session.CanAcceptCalls &&
            connection.VersionControlReady &&
            connection.AuthenticationContext is { } auth && !auth.IsExpiredOn(_runtimeContext.TimeProvider) &&
            _connectionRegistry.TryGetValue(connection.Session.Id, out var current) && ReferenceEquals(current, connection);

    internal Task<WireVersionInventorySnapshot> QueryClientVersionInventoryCoreAsync(ServerConnectionState connection, CancellationToken ct)
    {
        if (!_connectionRegistry.TryGetValue(connection.Session.Id, out var current) || !ReferenceEquals(current, connection) ||
            !connection.VersionControlReady ||
            connection.AuthenticationContext is not { } auth || auth.IsExpiredOn(_runtimeContext.TimeProvider))
            throw new SharpLinkException(SharpLinkErrorCode.Unavailable, "No authenticated Ready peer for the private inventory query.");
        return connection.Session.QueryClientVersionInventoryCoreAsync(ReadVersionSessionAuthority(connection), ct);
    }

    private async ValueTask HandleVersionInventoryAsync(ServerConnectionState connection, ulong operation, CancellationToken ct)
    {
        var session = connection.Session;
        var ready = session.AcceptServerInventoryQuery(operation);
        var authority = ReadVersionSessionAuthority(connection);
        var authenticated = ready && connection.AuthenticationContext is { } auth && !auth.IsExpiredOn(_runtimeContext.TimeProvider);
        var snapshot = CaptureServerVersionInventory(authority, session.VersionInventoryReplyCapacity,
            connection, authenticated);
        using var timer = new CancellationTokenSource(RpcSession.ContractBindingTimeout, _runtimeContext.TimeProvider);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct, timer.Token);
        await session.SendServerInventoryReplyAsync(operation, snapshot, budget.Token).ConfigureAwait(false);
    }

    private WireVersionInventorySnapshot CaptureServerVersionInventory(
        VersionSessionAuthority authority, int capacity, ServerConnectionState? peer, bool authenticated)
    {
        var status = WireVersionInventoryStatus.Unavailable;
        var revision = 0L;
        WireVersionInventoryEntry[] entries = [];
        lock (_registryGate)
        {
            if (peer is null
                ? CurrentState is ServerState.Created or ServerState.Starting or ServerState.Running
                : authenticated && CurrentState == ServerState.Running &&
                    peer.LifecycleState == ServerConnectionLifecycleState.Ready)
            {
                revision = _registryGeneration;
                var services = Volatile.Read(ref _services);
                if (services.Count > capacity)
                {
                    status = WireVersionInventoryStatus.CapacityExceeded;
                }
                else
                {
                    status = WireVersionInventoryStatus.Current;
                    entries = new WireVersionInventoryEntry[services.Count];
                    var written = 0;
                    foreach (var (id, service) in services)
                    {
                        if (service.AcceptsCalls)
                            entries[written++] = new(id, service.RegisteredContractFingerprint, service.VersionTarget);
                    }
                    if (written != entries.Length)
                        Array.Resize(ref entries, written);
                }
            }
        }
        Array.Sort(entries, static (left, right) => left.Contract.CompareTo(right.Contract));
        return new(authority, _bindingRegistryEpoch, revision, status, entries);
    }
}
