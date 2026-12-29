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
            if (Volatile.Read(ref _shared.Ready) is { } ready &&
                ready.TryGetReadyPinnedConnection(out var pinned) && _owner.IsPreparationConnectionCurrent(pinned))
            {
                _owner.ValidateRemoteContractOnConnection(_schema, pinned.Session, pinnedSchema: true);
                return ready;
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
            _owner.ValidateRemoteContractOnConnection(_schema, connection.Session, pinnedSchema: true);
            return site;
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
