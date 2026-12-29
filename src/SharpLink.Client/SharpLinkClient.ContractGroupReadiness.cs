namespace SharpLink.Client;

internal sealed partial class SharpLinkClient
{
    private enum GroupReadiness { Wait, Retry, Ready }

    // Do not retain obsolete connection or registration snapshots while waiting for a
    // publication. Only the shared preparation operation owns its work across waiters.
    private async ValueTask<GroupReadiness> PrepareContractGroupAsync(
        Type[] types, RpcDeadline deadline, CancellationToken ct)
    {
        if (Volatile.Read(ref _stopStarted) != 0)
            throw CreateConnectionClosedException("Client stopped during contract preparation.");
        var version = Volatile.Read(ref _readyConnectionVersion);
        var publication = Volatile.Read(ref _readinessPublication);
        ThrowIfReadinessWaitCannotContinue(publication.Phase);
        if (!IsReadinessSatisfied(publication.Snapshot, 1))
            return GroupReadiness.Wait;

        var registrations = _assemblyRegistry.CaptureProxySnapshot();
        var manifests = Volatile.Read(ref _remoteContractManifestSnapshot);
        var peers = CaptureReadyPreparationConnections();
        if (peers.Length != publication.Facts.ReadyConnections ||
            Array.Exists(peers, static peer => !peer.CanAcceptCalls))
            return GroupReadiness.Wait;

        // Use actual ready peers. A lingering manifest from a draining connection
        // must neither stand in for a new peer nor block the current group.
        var catalogs = new ProtocolV2ContractManifest[peers.Length];
        for (var i = 0; i < peers.Length; i++)
        {
            foreach (var binding in manifests)
                if (ReferenceEquals(binding.Session, peers[i].Session))
                {
                    catalogs[i] = binding.Manifest;
                    break;
                }
            if (catalogs[i] is null)
                return GroupReadiness.Wait;
        }

        var prepared = new PreparedBindingSite[types.Length];
        var missing = false;
        for (var i = 0; i < types.Length; i++)
        {
            if (!registrations.TryGetValue(types[i], out var registration) ||
                registration.Module is { State: not SharpLinkDynamicModuleState.Running } ||
                Array.Exists(catalogs, catalog => !catalog.Contracts.ContainsKey(registration.Descriptor.ContractId)))
            {
                missing = true;
                continue;
            }

            var site = new PreparedContractSite(this, registration, null, registration.ContractPreparationState.Get());
            try
            {
                prepared[i] = await site.BindForCallAsync(deadline, ct).ConfigureAwait(false);
            }
            catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.Unavailable)
            {
                // The signal was captured before this attempt. A new catalog,
                // released version scope or settled exact Prepare can all wake us.
                return GroupReadiness.Wait;
            }
            catch (Exception error) when (!ct.IsCancellationRequested &&
                error is (OperationCanceledException or SharpLinkException
                { Code: SharpLinkErrorCode.ConnectionClosed or SharpLinkErrorCode.FailedPrecondition }) &&
                (!CurrentSnapshot() || Array.Exists(peers, static peer => !peer.CanAcceptCalls)))
            {
                return GroupReadiness.Retry;
            }
        }
        if (missing)
            return GroupReadiness.Wait;

        // A grant obtained before another Bind awaited its reply can already have
        // retired. Confirm all the same pinned publications together after the last
        // await. Check the immutable catalogs and topology stamp around that pass.
        ct.ThrowIfCancellationRequested();
        if (deadline.IsExpired(_runtimeContext.TimeProvider))
            throw CreateDeadlineExceededException();
        if (!CurrentSnapshot())
            return GroupReadiness.Retry;
        for (var i = 0; i < types.Length; i++)
        {
            var registration = registrations[types[i]];
            var preparation = registration.ContractPreparationState.Get();
            if (registration.Module is { State: not SharpLinkDynamicModuleState.Running } ||
                !ReferenceEquals(prepared[i], Volatile.Read(ref preparation.Ready)) ||
                !prepared[i].TryGetReadyPinnedConnection(out var peer) ||
                Array.IndexOf(peers, peer) < 0 || !IsPreparationConnectionCurrent(peer))
                return GroupReadiness.Retry;
        }
        ct.ThrowIfCancellationRequested();
        return CurrentSnapshot() && Volatile.Read(ref _stopStarted) == 0 &&
            Array.TrueForAll(peers, static peer => peer.CanAcceptCalls)
            ? GroupReadiness.Ready : GroupReadiness.Retry;

        bool CurrentSnapshot() =>
            version == Volatile.Read(ref _readyConnectionVersion) &&
            ReferenceEquals(publication, Volatile.Read(ref _readinessPublication)) &&
            ReferenceEquals(registrations, _assemblyRegistry.CaptureProxySnapshot()) &&
            ReferenceEquals(manifests, Volatile.Read(ref _remoteContractManifestSnapshot));
    }
}
