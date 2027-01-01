namespace SharpLink.Client;

/// <summary>Controls routing between compatible bindings on one authenticated session.</summary>
/// <remarks>
/// Prepare the proxy or discovered schema view first. Omit the connection selector only for a single ready connection.
/// Opting in authorizes the locally bound candidate to take over if the old generation is withdrawn.
/// The peer cannot install a binding or supply a routing policy through a catalog notification.
/// </remarks>
public static class SharpLinkClientCanaryExtensions
{
    /// <summary>
    /// Binds a newer compatible generation alongside the current binding, retaining the primary.
    /// Returns false if no newer generation is available or the candidate is rejected.
    /// Cancellation before publication abandons the candidate. A pending reply is consumed and
    /// any late grant released under the session deadline, which can briefly keep binding control busy.
    /// </summary>
    public static ValueTask<bool> PrepareCanaryAsync(this ISharpLinkClient client, long contractId,
        ISharpLinkGenerationRouter router, CancellationToken cancellationToken = default,
        SharpLinkVersionConnection? connection = null)
    {
        ArgumentNullException.ThrowIfNull(router);
        return RequireClient(client).PrepareGenerationAsync(connection, contractId, router, cancellationToken);
    }

    /// <summary>
    /// Enables best-effort background binding on catalog changes for this prepared contract.
    /// Replacing or stopping the watch revokes pending attempts from that watch.
    /// Pass null to stop watching. This leaves an already bound candidate in place.
    /// </summary>
    public static void WatchCanary(this ISharpLinkClient client, long contractId,
        ISharpLinkGenerationRouter? router, SharpLinkVersionConnection? connection = null)
        => RequireClient(client).WatchGeneration(connection, contractId, router);

    /// <summary>Switches to the bound candidate, stops watching and releases the old binding.</summary>
    public static ValueTask<bool> PromoteCanaryAsync(this ISharpLinkClient client, long contractId,
        CancellationToken cancellationToken = default, SharpLinkVersionConnection? connection = null)
        => RequireClient(client).GenerationConnection(connection).Session
            .FinishCanaryAsync(contractId, promote: true, cancellationToken);

    /// <summary>Returns to the primary, stops watching and releases the candidate binding.</summary>
    public static ValueTask<bool> DiscardCanaryAsync(this ISharpLinkClient client, long contractId,
        CancellationToken cancellationToken = default, SharpLinkVersionConnection? connection = null)
        => RequireClient(client).GenerationConnection(connection).Session
            .FinishCanaryAsync(contractId, promote: false, cancellationToken);

    private static SharpLinkClient RequireClient(ISharpLinkClient client)
    {
        ArgumentNullException.ThrowIfNull(client);
        return client as SharpLinkClient
            ?? throw new NotSupportedException("This client does not support same-session canaries.");
    }
}

internal sealed partial class SharpLinkClient
{
    private bool _catalogWorkerStarted;
    private CanarySignal? _canarySignal;

    internal ClientConnection GenerationConnection(SharpLinkVersionConnection? connection)
        => connection is null ? RequireSingleVersionConnection() : RequireVersionConnection(connection);

    internal async ValueTask<bool> PrepareGenerationAsync(SharpLinkVersionConnection? selector, long contractId,
        ISharpLinkGenerationRouter router, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var connection = GenerationConnection(selector);
        var snapshot = await QueryRemoteVersionInventoryOnAsync(connection, ct).ConfigureAwait(false);
        return await BindGenerationAsync(connection.Session, snapshot.Select(contractId), router, ct)
            .ConfigureAwait(false);
    }

    private ValueTask<bool> BindGenerationAsync(RpcSession session, ObservedVersionTarget observed,
        ISharpLinkGenerationRouter router, CancellationToken ct, CanaryWatch? watch = null)
    {
        var primary = session.CaptureGenerationSource(observed.Contract, out var discovered);
        if (discovered is not null)
            return session.PrepareCanaryAsync(observed, router, ct, primary, discovered, watch, schema: true);
        foreach (var registration in _assemblyRegistry.CaptureProxySnapshot().Values)
        {
            if (registration.Descriptor.ContractId != observed.Contract)
                continue;
            if (registration.AssemblyFingerprint != primary.Hash ||
                registration.Module is { State: not SharpLinkDynamicModuleState.Running })
                return ValueTask.FromResult(false);
            var signatures = CaptureMethodSignatures(registration);
            return session.PrepareCanaryAsync(observed, router, ct, primary, signatures, watch);
        }
        return session.PrepareCanaryAfterProxyRemovalAsync(observed, router, ct, primary, watch, HasRegisteredProxy);
    }

    // Called under the session binding gate. Only read the immutable snapshot.
    private bool HasRegisteredProxy(long contract)
    {
        foreach (var registration in _assemblyRegistry.CaptureProxySnapshot().Values)
            if (registration.Descriptor.ContractId == contract)
                return true;
        return false;
    }

    private static HandshakeMethod[] CaptureMethodSignatures(ClientProxyRegistration registration)
        => registration.Descriptor.Methods.Select(static method =>
            new HandshakeMethod(method.MethodId, method.NativeBinding)).ToArray();

    internal void WatchGeneration(SharpLinkVersionConnection? selector, long contractId, ISharpLinkGenerationRouter? router)
    {
        var connection = GenerationConnection(selector);
        var signal = LazyInitializer.EnsureInitialized(ref _canarySignal, static () => new CanarySignal());
        connection.Session.SetGenerationWatch(contractId, router, signal);
        lock (_poolGate)
        {
            if (!_catalogWorkerStarted && !_poolStopping && Volatile.Read(ref _stopStarted) == 0 && router is not null)
            {
                _catalogWorkerStarted = true;
                using var flow = ExecutionContext.IsFlowSuppressed() ? default : ExecutionContext.SuppressFlow();
                TrackFrameworkTask(Task.Run(() => WatchRouteCatalogAsync(signal)), "RouteCatalogChanged");
                return;
            }
        }
        signal.Pulse();
    }

    // The existing versioned manifest broadcast carries the advisory
    // RouteCatalogChanged signal. Capture the signal before inspecting inventory
    // so a concurrent publication cannot be lost. No work on the receive loop.
    private async Task WatchRouteCatalogAsync(CanarySignal signal)
    {
        var ct = _shutdownCts.Token;
        Task? scheduled = null;
        try
        {
            while (!ct.IsCancellationRequested && Volatile.Read(ref _stopStarted) == 0)
            {
                var changed = signal.Changed;
                // A timer retries only sessions that were busy. A concurrent
                // signal still requests a full pass, including new watches.
                var retryOnly = ReferenceEquals(changed, scheduled);
                if (await ReconcileCanariesAsync(retryOnly, ct).ConfigureAwait(false))
                {
                    scheduled = changed;
                    await Task.Delay(TimeSpan.FromMilliseconds(250), ct).ConfigureAwait(false);
                }
                else
                {
                    scheduled = null;
                    await changed.WaitAsync(ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private long ReadCanaryCatalogGeneration(RpcSession session)
    {
        foreach (var binding in Volatile.Read(ref _remoteContractManifestSnapshot))
            if (ReferenceEquals(binding.Session, session))
                return binding.Manifest.Generation;
        return -1;
    }

    private async Task<bool> ReconcileCanariesAsync(bool retryOnly, CancellationToken ct)
    {
        var retry = false;
        foreach (var connection in CaptureReadyPreparationConnections())
        {
            var session = connection.Session;
            if (session.GetGenerationWatches() is not { } watches ||
                retryOnly && !watches.Exists(static item => item.Watch.RetryPending))
                continue;

            // Only the original session and catalog are known to be full.
            // Capture before the query so an older reply cannot suppress a
            // manifest update received while the exchange was in flight.
            var generation = ReadCanaryCatalogGeneration(session);
            var query = false;
            foreach (var (_, watch) in watches)
            {
                query |= watch.InventoryFullAt != generation;
                watch.RetryPending = false;
            }
            if (!query)
                continue;
            try
            {
                // Keep the wire outcome distinct from temporary local control
                // contention. Public queries still report ResourceExhausted.
                var snapshot = await session.QueryVersionInventoryCoreAsync(ct).ConfigureAwait(false);
                if (snapshot.Status == WireVersionInventoryStatus.CapacityExceeded)
                {
                    foreach (var (_, watch) in watches)
                        watch.InventoryFullAt = generation;
                    continue;
                }
                if (snapshot.Status != WireVersionInventoryStatus.Current)
                    continue;
                foreach (var (contract, watch) in watches)
                {
                    watch.InventoryFullAt = null;
                    foreach (var entry in snapshot.Entries)
                    {
                        if (entry.Contract != contract)
                            continue;
                        await BindGenerationAsync(session, snapshot.Select(contract), watch.Router, ct, watch)
                            .ConfigureAwait(false);
                        break;
                    }
                }
            }
            catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.ResourceExhausted)
            {
                // An ordinary bind or inventory query can own this session temporarily.
                foreach (var (_, watch) in watches)
                    watch.RetryPending = true;
                retry = true;
            }
            catch (Exception error) when (error is not OutOfMemoryException and not StackOverflowException)
            {
                // A catalog notification is advisory. Preserve ordinary RPCs
                // and reconcile on the next change or explicit PrepareCanary.
            }
        }
        return retry;
    }
}
