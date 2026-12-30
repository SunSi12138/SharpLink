namespace SharpLink.Client;

public sealed partial class SharpLinkClientBuilder
{
    // Skip the process-wide generated catalog for tools that exclusively use discovered contracts.
    internal ISharpLinkClient BuildSchemaOnly() => Materialize(CompileForBuild(FixedGeneratedManifestSource.Empty));
}

internal sealed partial class SharpLinkClient
{
    // Never registered in the local assembly registry. This marker is private so it cannot
    // alias the contract type of a generated proxy, including a collectible one.
    private sealed class DiscoveredContract
    {
        private static readonly ConditionalWeakTable<SharpLinkClient, DiscoveredContract> Clients = new();
        private readonly Dictionary<(long Id, RpcHash128 Hash), WeakReference<ContractPreparation>> _sites = [];

        // Separate views of a contract must join the same Bind, otherwise one could retire
        // the other's live receipt. Keep only the route state shared, never the method table.
        internal static ContractPreparation Acquire(SharpLinkClient client, long id, RpcHash128 hash)
        {
            var sites = Clients.GetValue(client, static _ => new DiscoveredContract())._sites;
            lock (sites)
            {
                var key = (id, hash);
                if (sites.TryGetValue(key, out var weak) && weak.TryGetTarget(out var existing))
                    return existing;
                foreach (var item in sites)
                    if (!item.Value.TryGetTarget(out _))
                        sites.Remove(item.Key);
                var preparation = new ContractPreparation();
                sites[key] = new(preparation);
                return preparation;
            }
        }
    }

    // A generated proxy may bind its method subset on a different assembly revision. Its
    // receipt echoes the client's hash, so neither a handshake receipt nor an already
    // published site proves which owner this physical session actually advertised.
    private sealed class SchemaContractSite : PreparedContractSite, IRpcContractChannel
    {
        private readonly SharpLinkClient _owner;
        private readonly ClientProxyRegistration _schema;
        private readonly PreparedContractSite _binding;
        private readonly ContractPreparation _shared;
        private readonly bool _sharesProxy;
        private WeakReference<PreparedGeneration>? _validated;
        private SchemaContractSite? _independent;

        // Leave the dispatcher's own pin empty. Every remote dispatch (including the first
        // read of a stream) checks the exact pin returned by the shared binding operation.
        // Nothing is added to the generated proxy's prepared-call path.
        internal SchemaContractSite(SharpLinkClient client, ClientProxyRegistration schema,
            ClientProxyRegistration negotiator, ContractPreparation shared)
            : base(client, schema, null, new ContractPreparation(), requireExplicitPreparation: false)
        {
            _owner = client;
            _schema = schema;
            _shared = shared;
            _sharesProxy = !ReferenceEquals(schema, negotiator);
            _binding = new PreparedContractSite(client, negotiator, null, shared);
        }

        async ValueTask IRpcContractChannel.PrepareAsync(TimeSpan timeout, CancellationToken cancellationToken)
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(timeout, SharpLinkTimer.MaximumDelay);
            cancellationToken.ThrowIfCancellationRequested();
            var deadline = RpcDeadline.Create(timeout, _owner._runtimeContext.TimeProvider);
            _ = await BindForCallAsync(deadline, cancellationToken).ConfigureAwait(false);
        }

        internal override async ValueTask<PreparedBindingSite> BindForCallAsync(
            RpcDeadline deadline, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (deadline.IsExpired(_owner._runtimeContext.TimeProvider))
                throw CreateDeadlineExceededException();
            if (Volatile.Read(ref _independent) is { } separate)
                return await separate.BindForCallAsync(deadline, cancellationToken).ConfigureAwait(false);
            if (Volatile.Read(ref _shared.Ready) is { } ready &&
                ready.TryGetReadyPinnedConnection(out var pinned) && _owner.IsPreparationConnectionCurrent(pinned))
            {
                if (ValidatePinned(ready, pinned.Session))
                    return ready;
                return await VerifyProxyAsync(ready, pinned, deadline, cancellationToken).ConfigureAwait(false);
            }

            // Reject a known mismatch on the sole ready peer before negotiating a subset.
            // Check the selected connection after the wait as well: another waiter or
            // a reconnect may have supplied a different physical session.
            var peers = _owner.CaptureReadyPreparationConnections();
            if (peers.Length == 1 && peers[0].CanAcceptCalls)
                _owner.ValidateRemoteContractOnConnection(_schema, peers[0].Session);
            var site = await _binding.BindForCallAsync(deadline, cancellationToken).ConfigureAwait(false);
            if (!site.TryGetReadyPinnedConnection(out var connection))
                throw PreparedBindingSite.Unavailable();
            if (ValidatePinned(site, connection.Session))
                return site;
            return await VerifyProxyAsync(site, connection, deadline, cancellationToken).ConfigureAwait(false);
        }

        // Readiness can be shared with a static proxy or another discovered
        // view. Only this view's own successful validation can cross a later
        // catalog change. Reuse the site's weak generation handle.
        private bool ValidatePinned(PreparedBindingSite site, RpcSession session)
        {
            if (site.SchemaPin is not { } pin || !pin.TryGetTarget(out var generation))
                throw PreparedBindingSite.Unavailable();
            var prior = Volatile.Read(ref _validated);
            var known = ReferenceEquals(pin, prior) ||
                prior is not null && prior.TryGetTarget(out var original) && ReferenceEquals(original, generation);
            _owner.ValidateRemoteContractOnConnection(_schema, session, known ? generation : null);
            if (known && generation.Primary.Hash == _schema.AssemblyFingerprint)
                return true;
            if (!CanUseNewGrant(generation, session))
                return false;
            Volatile.Write(ref _validated, pin);
            return true;
        }

        // A retained A declaration can be running on B when A is advertised
        // again. Only the view validated before that transition may follow B.
        // A new view must be safe on both branches of the same selection.
        private bool CanUseNewGrant(PreparedGeneration generation, RpcSession session,
            PreparedContractRoute? verified = null)
        {
            var selection = generation.ReadOpenSelectionOn(session) ?? throw PreparedBindingSite.Unavailable();
            var primary = selection.Primary;
            var hash = _schema.AssemblyFingerprint;
            if (primary.Hash != hash)
                throw new SharpLinkException(SharpLinkErrorCode.FailedPrecondition,
                    "This schema declaration was replaced. Fetch the current schema on a fresh connection.");
            if ((selection.Candidate is { } candidate && candidate.CanaryOwner != hash) ||
                (!_sharesProxy && primary.CanaryOwner != hash))
                throw new SharpLinkException(SharpLinkErrorCode.FailedPrecondition,
                    "The retained grant can select another schema owner. Complete the rollout or use a fresh connection.");
            return !_sharesProxy || primary.CanaryOwner == hash || ReferenceEquals(primary, verified);
        }

        // A method vector can bind an R2 proxy to R1 before R2 even exists.
        // The current catalog alone cannot retroactively identify that target.
        private async ValueTask<PreparedBindingSite> VerifyProxyAsync(PreparedBindingSite site,
            ClientConnection connection, RpcDeadline deadline, CancellationToken ct)
        {
            if (site.SchemaPin is not { } pin || !pin.TryGetTarget(out var generation))
                throw PreparedBindingSite.Unavailable();
            var route = generation.Primary;
            var session = connection.Session;
            if (session.FindSchemaRoute(_schema.Descriptor.ContractId, _schema.AssemblyFingerprint) is { } existing &&
                existing.CanaryOwner == _schema.AssemblyFingerprint)
                return await BindIndependentAsync(deadline, ct).ConfigureAwait(false);
            var clock = _owner._runtimeContext.TimeProvider;
            var remaining = deadline.GetRemaining(clock);
            using var timer = remaining <= SharpLinkTimer.MaximumDelay
                ? new CancellationTokenSource(remaining, clock) : null;
            using var budget = timer is null ? null : CancellationTokenSource.CreateLinkedTokenSource(timer.Token, ct);
            bool verified;
            try
            {
                verified = await ProxyOwnerEvidence.For(route).MatchesAsync(route, session,
                    _schema.AssemblyFingerprint, budget?.Token ?? ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw new OperationCanceledException(ct);
            }
            catch (OperationCanceledException) when (timer?.IsCancellationRequested == true)
            {
                throw CreateDeadlineExceededException();
            }
            ct.ThrowIfCancellationRequested();
            if (deadline.IsExpired(clock))
                throw CreateDeadlineExceededException();
            if (!site.TryGetReadyPinnedConnection(out var current) || !ReferenceEquals(current, connection) ||
                !_owner.IsPreparationConnectionCurrent(connection))
                throw PreparedBindingSite.Unavailable();
            _owner.ValidateRemoteContractOnConnection(_schema, session);
            if (CanUseNewGrant(generation, session, verified ? route : null))
            {
                Volatile.Write(ref _validated, pin);
                return site;
            }

            return await BindIndependentAsync(deadline, ct).ConfigureAwait(false);
        }

        // Never replace the generated grant or use its method-vector fallback.
        // A separate view negotiates its own fixed declaration on the live peer.
        private ValueTask<PreparedBindingSite> BindIndependentAsync(RpcDeadline deadline, CancellationToken ct)
        {
            var separate = LazyInitializer.EnsureInitialized(ref _independent, () =>
                new SchemaContractSite(_owner, _schema, _schema, DiscoveredContract.Acquire(_owner,
                    _schema.Descriptor.ContractId, _schema.AssemblyFingerprint)));
            return separate.BindForCallAsync(deadline, ct);
        }
    }

    // Share positive evidence between views of one physical grant, never across
    // rebinds, reconnects or promotions. Neither the key nor its session is rooted.
    private sealed class ProxyOwnerEvidence
    {
        private static readonly ConditionalWeakTable<PreparedContractRoute, ProxyOwnerEvidence> Evidence = new();
        private readonly SemaphoreSlim _gate = new(1, 1);
        private RpcHash128 _owner;

        internal static ProxyOwnerEvidence For(PreparedContractRoute route)
            => Evidence.GetValue(route, static _ => new());

        internal async ValueTask<bool> MatchesAsync(PreparedContractRoute route, RpcSession session,
            RpcHash128 declared, CancellationToken ct)
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (!_owner.IsEmpty)
                    return _owner == declared;
                var snapshot = await session.QueryVersionInventoryCoreAsync(ct).ConfigureAwait(false);
                if (snapshot.Status == WireVersionInventoryStatus.Current &&
                    snapshot.Authority == route.Acknowledgement.Authority)
                    foreach (var entry in snapshot.Entries)
                        if (entry.Contract == route.Acknowledgement.Contract && entry.Target == route.Target)
                        {
                            _owner = entry.Hash;
                            return _owner == declared;
                        }
                return false;
            }
            catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.ResourceExhausted)
            {
                // Inventory shares a slot with discovery. Contention cannot prove ownership.
                return false;
            }
            finally { _gate.Release(); }
        }
    }

    internal IRpcContractChannel CreateSchemaChannel(string name, long contractId, RpcHash128 assemblyHash,
        IReadOnlyList<SharpLinkGeneratedMethodDescriptor> methods)
    {
        EnsurePreparedFactoryAvailable();
        if (assemblyHash.IsEmpty)
            throw new SharpLinkException(SharpLinkErrorCode.FailedPrecondition, "Discovery requires an assembly fingerprint.");

        var descriptor = new SharpLinkGeneratedContractDescriptor(
            typeof(DiscoveredContract), name, contractId, assemblyHash.ToString(), methods,
            static (_, _) => throw new NotSupportedException("The discovered contract has no local proxy."),
            static _ => throw new NotSupportedException("The discovered contract has no local stub."));
        var registration = new ClientProxyRegistration(descriptor, null, RuntimeContext.Codecs, assemblyHash);
        // When a static proxy is present it owns the shared negotiation. A schema
        // mismatch must only fail the dynamic waiter, never a compatible typed waiter.
        foreach (var local in _proxies.Capture().Values)
            if (local.Module is null && local.Descriptor.ContractId == contractId && local.AssemblyFingerprint == assemblyHash)
                return new SchemaContractSite(this, registration, local, local.ContractPreparationState.Get());
        return new SchemaContractSite(this, registration, registration,
            DiscoveredContract.Acquire(this, contractId, assemblyHash));
    }
}
