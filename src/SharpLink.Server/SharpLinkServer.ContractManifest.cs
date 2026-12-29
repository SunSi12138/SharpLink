namespace SharpLink.Server;

internal sealed partial class SharpLinkServer
{
    private const string ManifestCapacityError = "The complete contract manifest exceeds the connection frame or send queue limit.";
    private int _contractManifestPublishScheduled;

    // Instance-scoped test barrier: delay only asynchronous broadcasts, never the handshake or
    // the independent control RPC response. Tests release it in finally before stopping the server.
    internal Func<Task>? ContractManifestPublishBarrierForTesting { get; set; }

    // Pause a selected broadcast after the connection passed its Ready check.
    internal Func<Task>? ContractManifestSendBarrierForTesting { get; set; }

    private ProtocolV2ContractManifest CreateContractManifestSnapshot()
    {
        lock (_registryGate)
            return CreateContractManifestSnapshotLocked();
    }

    private ProtocolV2ContractManifest CreateContractManifestSnapshotLocked()
    {
        var modules = _dynamicModules.Values.ToArray();
        var services = Volatile.Read(ref _services);
        var entries = new KeyValuePair<long, RpcHash128>[services.Count];
        var index = 0;
        foreach (var service in services.OrderBy(static pair => pair.Key))
        {
            var manifest = FindManifest(service.Value.ContractType.Assembly, modules);
            entries[index++] = new KeyValuePair<long, RpcHash128>(
                service.Key,
                manifest.RpcAssemblyHash);
        }
        return new ProtocolV2ContractManifest(_registryGeneration, entries);
    }

    private void ScheduleContractManifestPublish()
    {
        // Before Running there are no published callable sessions; their initial handshake reads
        // the current registry snapshot. Once draining starts, registry cleanup must not enqueue
        // fresh framework work or perturb shutdown failure aggregation.
        if (CurrentState != ServerState.Running)
            return;
        if (Interlocked.Exchange(ref _contractManifestPublishScheduled, 1) != 0)
            return;
        TrackFrameworkTask(PublishContractManifestUpdatesAsync(), "ContractManifestPublish");
    }

    private async Task PublishContractManifestUpdatesAsync()
    {
        await Task.Yield();
        long publishedGeneration = -1;
        try
        {
            while (CurrentState == ServerState.Running)
            {
                if (ContractManifestPublishBarrierForTesting is { } barrier)
                    await barrier().ConfigureAwait(false);
                var snapshot = CreateContractManifestSnapshot();
                publishedGeneration = snapshot.Generation;
                foreach (var connection in _connectionRegistry.SnapshotActive())
                {
                    var bootstrap = connection.BootstrapManifestGeneration;
                    if (bootstrap < 0 || bootstrap >= snapshot.Generation ||
                        connection.LifecycleState != ServerConnectionLifecycleState.Ready)
                        continue;
                    if (ContractManifestSendBarrierForTesting is { } sendBarrier)
                        await sendBarrier().ConfigureAwait(false);

                    // The shared scan never waits for one peer's send queue. A non-null
                    // slot has one owner. Overwrite pending work with the latest full
                    // snapshot rather than accumulating frames for a stalled peer.
                    if (Interlocked.Exchange(ref connection.PendingContractManifest, snapshot) is null)
                    {
                        var publish = PublishManifestToPeerAsync(connection, snapshot);
                        if (!publish.IsCompletedSuccessfully)
                            TrackFrameworkTask(publish, "ContractManifestPeer");
                    }
                }

                if (Volatile.Read(ref _registryGeneration) == publishedGeneration)
                    return;
                await Task.Yield();
            }
        }
        finally
        {
            Volatile.Write(ref _contractManifestPublishScheduled, 0);
            if (CurrentState == ServerState.Running &&
                Volatile.Read(ref _registryGeneration) != publishedGeneration)
            {
                ScheduleContractManifestPublish();
            }
        }
    }

    private async Task PublishManifestToPeerAsync(ServerConnectionState connection, ProtocolV2ContractManifest snapshot)
    {
        var session = connection.Session;
        try
        {
            while (connection.LifecycleState == ServerConnectionLifecycleState.Ready && session.CanAcceptCalls)
            {
                var capacity = Math.Min(session.NormalFramePayloadCapacity, _protocolOptions.MaxFramePayloadBytes);
                if (!ProtocolV2ContractManifestCodec.Fits(snapshot.OrderedContracts.Count, capacity))
                {
                    await RetireManifestPeerAsync(connection, ManifestCapacityError).ConfigureAwait(false);
                    break;
                }
                try
                {
                    session.SendContractManifest(snapshot);
                }
                catch (SharpLinkException full) when (full.Code == SharpLinkErrorCode.ResourceExhausted)
                {
                    // The complete frame fits an empty queue. Wait for temporary
                    // pressure to clear on this connection alone.
                    using var timer = new CancellationTokenSource(RpcSession.ContractBindingTimeout, _runtimeContext.TimeProvider);
                    using var budget = CancellationTokenSource.CreateLinkedTokenSource(
                        connection.ConnectionToken, session.LifetimeToken, timer.Token);
                    try
                    {
                        await session.SendContractManifestWithBackpressureAsync(snapshot, budget.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (timer.IsCancellationRequested &&
                        connection.LifecycleState == ServerConnectionLifecycleState.Ready && session.CanAcceptCalls)
                    {
                        await RetireManifestPeerAsync(connection, "Contract manifest send queue timed out.").ConfigureAwait(false);
                        break;
                    }
                }
                var next = Interlocked.CompareExchange(ref connection.PendingContractManifest, null, snapshot);
                if (ReferenceEquals(next, snapshot))
                    return;
                snapshot = next!;
            }
        }
        catch (Exception error) when (IsExpectedSessionShutdownException(error) ||
            error is OutboundFramePhaseException { Phase: RpcSessionProtocolPhase.Draining })
        {
            // A connection may enter drain after selection. Never tear down an
            // accepted call for a notification lost during ordinary shutdown.
        }
        catch (Exception error) when (error is not OutOfMemoryException and not StackOverflowException)
        {
            session.NotifyDisconnected(error);
        }
        Interlocked.Exchange(ref connection.PendingContractManifest, null);
    }

    private async Task RetireManifestPeerAsync(ServerConnectionState connection, string message)
    {
        if (connection.LifecycleState is ServerConnectionLifecycleState.Draining or ServerConnectionLifecycleState.Closed)
            return;

        connection.MarkDraining();
        try
        {
            using var timer = new CancellationTokenSource(RpcSession.ContractBindingTimeout, _runtimeContext.TimeProvider);
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(connection.ConnectionToken, timer.Token);
            await connection.Session.SendGoAwayAsync(connection.LastAcceptedRequestId,
                SharpLinkErrorCode.ResourceExhausted, message, budget.Token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OutOfMemoryException and not StackOverflowException)
        {
            // If even the reserved control lane is stalled the obsolete peer
            // must not continue accepting calls under its old advertisement.
            connection.Session.NotifyDisconnected(error);
        }
    }
}
