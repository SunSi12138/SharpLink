namespace SharpLink.Client;

internal sealed partial class SharpLinkClient
{
    // The public readiness counts can stay constant across a session replacement.
    // Advance this stamp before waking readers of each physical Ready snapshot.
    private long _readyConnectionVersion;

    internal sealed record BalancedHandshakeRoutes(
        long ConnectionVersion, PreparedBindingSite Prepared, PreparedBindingSite Routes);

    internal partial class PreparedContractSite
    {
        private bool _includeHandshakeRoutes;

        async ValueTask IRpcContractChannel.PrepareAsync(TimeSpan timeout, CancellationToken cancellationToken)
        {
            _ = await PrepareAsync(timeout, cancellationToken).ConfigureAwait(false);
            // The caller opted into the explicit cohort for this handle. Other
            // automatic handles on the same registration still follow grants.
            Volatile.Write(ref _includeHandshakeRoutes, false);
            if (_autoPrepareNewConnections)
                _client.EnableAutomaticPreparation(_registration);
        }

        private PreparedBindingSite? ReadPrepared() => _balancePreparedEndpoints
            ? Volatile.Read(ref _preparation.BalancedReady) : Volatile.Read(ref _preparation.Ready);

        // Only automatic calls can see this projection. In particular, PrepareAsync
        // still validates its entire snapshot and publishes it atomically to strict
        // handles. Never take a topology lock from the preparation gate.
        private PreparedBindingSite? ReadPreparedForCall()
        {
            if (!Volatile.Read(ref _includeHandshakeRoutes))
                return ReadPrepared();

            var cell = _registration.ContractPreparationState;
            var current = Volatile.Read(ref cell.HandshakeRoutes);
            var prepared = Volatile.Read(ref _preparation.BalancedReady);
            if (prepared is null)
                return null;

            var version = Volatile.Read(ref _client._readyConnectionVersion);
            if (current is not null && current.ConnectionVersion == version &&
                ReferenceEquals(current.Prepared, prepared))
                return current.Routes;

            // Build once on the first call after a membership or Prepare change.
            // Contending readers may build independently, but a delayed reader
            // cannot overwrite another publication. No worker, selector or Bind.
            var routes = IncludeHandshakeRoutes(prepared);
            var next = new BalancedHandshakeRoutes(version, prepared, routes);
            Interlocked.CompareExchange(ref cell.HandshakeRoutes, next, current);
            return routes;
        }

        private PreparedBindingSite IncludeHandshakeRoutes(PreparedBindingSite prepared)
        {
            var peers = _client.CaptureReadyPreparationConnections();
            if (peers.Length is 0 or > ContractPreparation.MaximumCohortSize)
                return prepared;

            List<PreparedRoute>? routes = null;
            var contract = _registration.Descriptor.ContractId;
            foreach (var peer in peers)
            {
                if (!peer.CanAcceptCalls || prepared.ContainsConnection(peer) ||
                    !peer.Session.TryCaptureHandshakeRoute(contract, _hash, out var grant))
                    continue;

                if (routes is null)
                {
                    routes = new(peers.Length);
                    foreach (var original in peers)
                        if (original.CanAcceptCalls && prepared.Find(original) is { } member)
                            routes.Add(member);
                }
                routes.Add(new PreparedRoute(peer, grant, grant.Acknowledgement));
            }
            return routes is null ? prepared : new PreparedBindingSite(routes.ToArray());
        }
    }
}
