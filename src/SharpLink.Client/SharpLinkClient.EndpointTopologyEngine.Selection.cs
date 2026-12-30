namespace SharpLink.Client;

internal sealed partial class SharpLinkClient
{
    private ClientConnection GetReadyConnection(
        RpcMethodDescriptor method,
        scoped Span<EndpointRetrySelectionState> retrySelection,
        AttemptOutcomeState? attemptOutcome,
        PreparedBindingSite prepared)
        => GetReadyConnectionOrAdmissionDenial(method, retrySelection, attemptOutcome, prepared, deferAdmissionDenial: false)!;

    private ClientConnection? GetReadyConnectionOrAdmissionDenial(
        RpcMethodDescriptor method,
        scoped Span<EndpointRetrySelectionState> retrySelection,
        AttemptOutcomeState? attemptOutcome,
        PreparedBindingSite prepared,
        bool deferAdmissionDenial)
    {
        if (ReferenceEquals(prepared, PreparedBindingSite.Unprepared))
            throw PreparedBindingSite.Unavailable();

        // Only a balanced cluster call may invoke the endpoint picker. An exact
        // route cannot follow a retry exclusion or a session refresh redirect.
        if (_cluster is not null && prepared.IsBalanced)
            return _cluster.GetReadyConnection(method, retrySelection, attemptOutcome,
                prepared: prepared, deferAdmissionDenial: deferAdmissionDenial);

        if (attemptOutcome is null)
            return ReservePreparedSite(prepared);

        SharpLinkEndpointCandidate candidate;
        if (_cluster is null)
        {
            if (_fixedEndpoint is null || ReadyConnectionCount == 0)
                return ReservePreparedSite(prepared);
            candidate = new(_fixedEndpoint, ReadyConnectionCount, ActiveClientCallCount, generation: 0);
        }
        else
        {
            ThrowIfSelectionClosed();
            if (!prepared.TryGetReadyPinnedConnection(out var owner) ||
                !TryGetPreparationClusterCandidate(owner, out candidate))
                throw PreparedBindingSite.Unavailable();
        }

        if (!attemptOutcome.TryAcquire(candidate))
        {
            if (_cluster is not null)
                throw new SharpLinkException(SharpLinkErrorCode.Unavailable,
                    "The endpoint admission policy rejected the prepared endpoint.");
            if (deferAdmissionDenial)
                return null;
            throw CreateFixedAdmissionRejection();
        }
        try
        {
            return ReservePreparedSite(prepared);
        }
        catch (Exception exception)
        {
            attemptOutcome.CompleteLocalFailure(exception);
            throw;
        }
    }

    private static SharpLinkException CreateFixedAdmissionRejection()
        => new(SharpLinkErrorCode.Unavailable, "The configured endpoint admission policy rejected the endpoint.");

    private void ThrowIfSelectionClosed()
    {
        if (_shutdownCts.IsCancellationRequested || DialPhase == ClientDialPhase.Stopped)
            throw CreateConnectionClosedException("Client is not accepting new calls.");
    }

    private ClientConnection ReservePreparedSite(PreparedBindingSite prepared)
    {
        ThrowIfSelectionClosed();
        if (prepared.IsBalanced)
            return FixedPool.SelectMember(null, reserveCall: true, prepared) ?? throw PreparedBindingSite.Unavailable();

        // The exact connection closes its own gate on retirement. No topology lock,
        // snapshot walk or endpoint policy is necessary on the ordinary pinned path.
        if (!prepared.TryGetReadyPinnedConnection(out var connection) ||
            !connection.TryReserveExactCallAdmission())
            throw PreparedBindingSite.Unavailable();
        return connection;
    }

    private abstract partial class EndpointTopologyEngine<TEndpoint>
    {
        public readonly partial struct Pool
        {
            public ClientConnection ReservePeer()
            {
                // A raw route was granted by one listener session. In particular a
                // health probe's ability to follow a refresh redirect is unsafe here.
                if (_owner._cluster is null && Volatile.Read(ref _owner._readyConnections) is [var connection] &&
                    connection.Session.ReverseTransport is not null && connection.TryReserveExactCallAdmission())
                    return connection;
                throw CreateConnectionClosedException("The peer connection is unavailable.");
            }

            public ClientConnection? SelectMember(TEndpoint? endpoint, bool reserveCall, PreparedBindingSite? prepared)
            {
                var selected = endpoint is null
                    ? SelectFixedMember(prepared!)
                    : EndpointSelectionKernel.SelectConnection(endpoint.ReadyConnections, reserveCall, prepared);
                if (reserveCall && selected is not null && selected.ActiveCallCount != 0)
                {
                    // Expansion opens a transport. The binding owner controls membership.
                    if (endpoint is null)
                        _owner.EnsureExpansion();
                    else
                        _engine!.EnsureExpansion(endpoint);
                }
                return selected;
            }

            private ClientConnection? SelectFixedMember(PreparedBindingSite prepared)
            {
                // Preserve least-load selection including reservations in transfer. Read
                // a second snapshot only if a concurrent cut closed the selected gate.
                for (var attempt = 0; attempt < 2; attempt++)
                {
                    ClientConnection? selected = null;
                    var leastLoad = long.MaxValue;
                    foreach (var candidate in Volatile.Read(ref _owner._readyConnections))
                    {
                        if (!candidate.CanAcceptCalls || prepared.Find(candidate) is null)
                            continue;
                        var load = (long)candidate.ActiveCallCount + candidate.CallAdmissionReservationCount;
                        if (load < leastLoad)
                        {
                            selected = candidate;
                            leastLoad = load;
                            if (load == 0)
                                break;
                        }
                    }
                    if (selected is null)
                        break;
                    if (selected.TryReserveExactCallAdmission())
                        return selected;
                }
                return null;
            }
        }
    }
}
