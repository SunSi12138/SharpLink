namespace SharpLink.Client;

internal sealed partial class SharpLinkClient
{
    internal readonly record struct RejectedBinding(ClientConnection Peer, Exception Error);

    internal sealed class PrepareOperation(ClientConnection? connection, ObservedVersionTarget? observation,
        ClientConnection[]? cohort, object? manifest)
    {
        internal ClientConnection? FixedConnection { get; } = connection;
        // FixedConnection is null for a normal pin. Record the leader's actual
        // choice before Bind so later callers can distinguish retired work.
        internal ClientConnection? SelectedConnection;
        // Only the leader writes, in snapshot order, before signaling completion.
        // A failed batch stops further Binds, bounding the list to one batch.
        internal List<RejectedBinding>? Rejections;
        internal void RecordRejection(int index, Exception error) =>
            (Rejections ??= []).Add(new(Cohort![index], error));

        internal void ThrowIfRejected(ClientConnection peer)
        {
            if (Rejections is null)
                return;
            foreach (var rejection in Rejections)
                if (ReferenceEquals(peer, rejection.Peer))
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(rejection.Error);
        }

        internal bool FullyRetired => Cohort is { } peers
            ? Array.TrueForAll(peers, static peer => !peer.CanAcceptCalls)
            : Volatile.Read(ref SelectedConnection) is { CanAcceptCalls: false };
        internal bool LostMember => Cohort is { } peers
            ? Array.Exists(peers, static peer => !peer.CanAcceptCalls)
            : FullyRetired;
        internal ObservedVersionTarget? Observation { get; } = observation;
        internal ClientConnection[]? Cohort { get; } = cohort;
        internal bool MatchesSnapshot(ClientConnection[] peers, object snapshot) =>
            ReferenceEquals(manifest, snapshot) && Cohort is { } members && members.Length == peers.Length &&
            Array.TrueForAll(peers, peer => Array.IndexOf(members, peer) >= 0);
        internal TaskCompletionSource<PreparedBindingSite> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    internal partial class PreparedContractSite
    {
        // Only physical Bind failures reach this check. Local waiter and cohort
        // limits apply before Bind. A busy session control has no wire detail.
        private static bool IsMemberRejection(SharpLinkException error) =>
            error.Code is SharpLinkErrorCode.FailedPrecondition or SharpLinkErrorCode.Unavailable ||
            error is
            {
                Code: SharpLinkErrorCode.ResourceExhausted,
                DetailCode: SharpLinkErrorDetails.Unspecified or SharpLinkErrorDetails.ResourceExhausted.PreparedBindingCapacity
            };

        private static void ValidateCohortSize(int count)
        {
            if (count == 0)
                throw PreparedBindingSite.Unavailable();
            if (count > ContractPreparation.MaximumCohortSize)
                throw new SharpLinkException(SharpLinkErrorCode.ResourceExhausted, "Too many Ready Sessions for one prepared cohort.");
        }

        private void StartPreparation(PrepareOperation operation, ref bool reserved)
        {
            // Register before selection so Stop can drain even a blocked custom selector.
            bool registered;
            lock (_client._poolGate)
            {
                registered = !_client._poolStopping;
                if (registered)
                    _client.TrackFrameworkTask(operation.Completion.Task, "NStudySitePrepare",
                        TaskObservationMode.ExternallyObserved);
            }
            if (!registered)
            {
                FinishPreparation(operation, null, CreateConnectionClosedException("Client is not accepting Prepare."));
                _ = operation.Completion.Task.Exception;
                return;
            }

            // Only an automatic static call can start without a reservation.
            // Reuse the same shared operation, selection and publication gates,
            // but allocate no timer or waiter for a synchronous grant hit.
            if (!reserved)
            {
                PreparedBindingSite? ready;
                try
                {
                    EnsureLocalReady();
                    ready = TryReuseStaticGrants(operation);
                    if (ready is null)
                    {
                        _client.ReserveContractPrepareWaiter();
                        reserved = true;
                    }
                }
                catch (Exception error)
                {
                    FinishPreparation(operation, null, error);
                    _ = operation.Completion.Task.Exception;
                    return;
                }
                if (ready is not null)
                {
                    FinishPreparation(operation, ready, null);
                    return;
                }
            }
            _ = RunPreparationAsync(operation);
        }

        private PreparedBindingSite? TryReuseStaticGrants(PrepareOperation operation)
        {
            if (operation.Cohort is not { } peers)
            {
                // A miss must bind this exact choice without invoking the selector again.
                var selected = _client.SelectPreparationConnection();
                Volatile.Write(ref operation.SelectedConnection, selected);
                if (FindExistingRoute(selected) is not { } route)
                    return null;
                if (!route.IsReadyOn(selected) || !_client.IsPreparationConnectionCurrent(selected))
                    throw PreparedBindingSite.Unavailable();
                return new(route);
            }

            PreparedRoute[]? routes = null;
            for (var i = 0; i < peers.Length; i++)
            {
                if (FindExistingRoute(peers[i]) is not { } route)
                    return null;
                routes ??= new PreparedRoute[peers.Length];
                routes[i] = route;
            }
            return ConfirmPreparedCohort(peers, routes!);
        }

        private PreparedBindingSite ConfirmPreparedCohort(ClientConnection[] peers, PreparedRoute[] routes)
        {
            for (var i = 0; i < peers.Length; i++)
                if (!routes[i].IsReadyOn(peers[i]) || !_client.IsPreparationConnectionCurrent(peers[i]))
                    throw PreparedBindingSite.Unavailable();
            return new(routes);
        }
    }
}
