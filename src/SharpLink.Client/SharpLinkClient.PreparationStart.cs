namespace SharpLink.Client;

internal sealed partial class SharpLinkClient
{
    internal partial class PreparedContractSite
    {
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
