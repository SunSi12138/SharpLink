namespace SharpLink.Client;

internal sealed partial class SharpLinkClient
{
    // The signal owns no sessions, assemblies, proxies or waiter registrations. WaitAsync removes
    // each canceled caller's continuation; unrelated waiters and connectivity continue unchanged.
    private TaskCompletionSource _remoteContractChanged =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public ValueTask WaitForRemoteContractAsync(
        long contractId,
        RpcHash128 rpcAssemblyHash,
        CancellationToken cancellationToken = default)
    {
        if (contractId == 0)
            throw new ArgumentOutOfRangeException(nameof(contractId), "A nonzero wire contract ID is required.");
        if (rpcAssemblyHash.IsEmpty)
            throw new ArgumentException("An exact nonempty RPC assembly hash is required.", nameof(rpcAssemblyHash));
        cancellationToken.ThrowIfCancellationRequested();
        return WaitForRemoteContractCoreAsync(contractId, rpcAssemblyHash, null, cancellationToken);
    }

    public ValueTask WaitForRemoteContractAsync(
        long contractId,
        RpcHash128 rpcAssemblyHash,
        RpcHash128 previousRpcAssemblyHash,
        CancellationToken cancellationToken = default)
    {
        if (contractId == 0)
            throw new ArgumentOutOfRangeException(nameof(contractId), "A nonzero wire contract ID is required.");
        if (rpcAssemblyHash.IsEmpty)
            throw new ArgumentException("An exact nonempty RPC assembly hash is required.", nameof(rpcAssemblyHash));
        if (previousRpcAssemblyHash.IsEmpty)
            throw new ArgumentException("An exact nonempty previous RPC assembly hash is required.", nameof(previousRpcAssemblyHash));
        cancellationToken.ThrowIfCancellationRequested();
        return WaitForRemoteContractCoreAsync(contractId, rpcAssemblyHash, previousRpcAssemblyHash, cancellationToken);
    }

    private async ValueTask WaitForRemoteContractCoreAsync(
        long contractId,
        RpcHash128 rpcAssemblyHash,
        RpcHash128? previousRpcAssemblyHash,
        CancellationToken cancellationToken)
    {
        await WaitForReadinessAsync(1, cancellationToken).ConfigureAwait(false);
        while (true)
        {
            // Capture the signal BEFORE inspecting facts so publication cannot lose a wakeup.
            var changed = Volatile.Read(ref _remoteContractChanged).Task;
            cancellationToken.ThrowIfCancellationRequested();
            if (IsRemoteContractReady(contractId, rpcAssemblyHash, previousRpcAssemblyHash, cancellationToken))
                return;
            await changed.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    // Keep physical sessions and catalogs out of the suspended wait. A handshake
    // can publish a catalog before admission, and a draining peer can retain one.
    private bool IsRemoteContractReady(long contractId, RpcHash128 expected, RpcHash128? previous,
        CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _stopStarted) != 0)
            throw CreateConnectionClosedException("Client stopped before remote contract readiness was observed.");
        var version = Volatile.Read(ref _readyConnectionVersion);
        var publication = Volatile.Read(ref _readinessPublication);
        ThrowIfReadinessWaitCannotContinue(publication.Phase);
        if (!IsReadinessSatisfied(publication.Snapshot, 1))
            return false;

        var bindings = Volatile.Read(ref _remoteContractManifestSnapshot);
        var peers = CaptureReadyPreparationConnections();
        if (peers.Length != publication.Facts.ReadyConnections)
            return false;

        var matched = 0;
        foreach (var peer in peers)
        {
            foreach (var binding in bindings)
            {
                if (!ReferenceEquals(binding.Session, peer.Session))
                    continue;
                if (!binding.Manifest.Contracts.TryGetValue(contractId, out var remoteHash))
                    break;
                if (remoteHash == expected)
                    matched++;
                else if (remoteHash != previous)
                {
                    if (!StillCurrent())
                        return false;
                    throw new SharpLinkException(
                        SharpLinkErrorCode.FailedPrecondition,
                        $"RPC assembly compatibility mismatch for contract {contractId}. " +
                        $"Local RpcAssemblyHash='{expected}', remote RpcAssemblyHash='{remoteHash}', " +
                        $"session='{binding.Session.Id}', remote manifest generation={binding.Manifest.Generation}.");
                }
                break;
            }
        }
        return matched == peers.Length && StillCurrent();

        // A refresh can change membership without changing the published counts.
        // Both success and incompatibility must describe the same live snapshot.
        bool StillCurrent()
        {
            cancellationToken.ThrowIfCancellationRequested();
            return version == Volatile.Read(ref _readyConnectionVersion) &&
                ReferenceEquals(publication, Volatile.Read(ref _readinessPublication)) &&
                ReferenceEquals(bindings, Volatile.Read(ref _remoteContractManifestSnapshot)) &&
                Array.TrueForAll(peers, static peer => peer.CanAcceptCalls) &&
                Volatile.Read(ref _stopStarted) == 0;
        }
    }

    internal long GetRemoteManifestGenerationForDiagnostics(RpcSession session)
    {
        foreach (var binding in Volatile.Read(ref _remoteContractManifestSnapshot))
            if (ReferenceEquals(binding.Session, session))
                return binding.Manifest.Generation;
        return -1;
    }

    private void PulseContractReadiness() =>
        Interlocked.Exchange(ref _remoteContractChanged,
            new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();

    private void PulseRemoteContractWaiters()
    {
        PulseContractReadiness();
        Volatile.Read(ref _canarySignal)?.Pulse();
    }
}
