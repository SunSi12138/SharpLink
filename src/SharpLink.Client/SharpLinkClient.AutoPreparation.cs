namespace SharpLink.Client;

internal sealed partial class SharpLinkClient
{
    private bool _automaticPreparationStarted;

    // Only a successfully constructed proxy or channel can change shared options.
    private void ApplyContractOptions(ClientProxyRegistration registration, RpcProxyOptions? options)
    {
        if (options?.RequireExplicitPreparation == true)
            ExcludeImplicitContract(registration);
        if (options?.AutoPrepareNewConnections == true)
            TryEnableAutomaticPreparation(registration, optIn: true);
    }

    private void TryEnableAutomaticPreparation(ClientProxyRegistration registration, bool optIn = false)
    {
        var cell = registration.ContractPreparationState;
        if (Volatile.Read(ref cell.Automatic) is not null)
            return;

        // A different handle may publish the first cohort before or after opt-in.
        // Pair the two events under the publication gate, never on a hot call.
        var preparation = cell.Get();
        lock (preparation.Gate)
        {
            if (optIn)
                preparation.AutomaticPreparationRequested = true;
            if (!preparation.AutomaticPreparationRequested || preparation.BalancedReady is null || preparation.Coordinating)
                return;
        }

        // Keep neither the user's generated service nor its per-call metadata alive.
        // A new local registration gets a different cell, even if its hash is unchanged.
        var site = new PreparedContractSite(this, registration, null, preparation, balancePreparedEndpoints: true);
        lock (_poolGate)
        {
            if (_poolStopping || Volatile.Read(ref _stopStarted) != 0 || cell.Automatic is not null ||
                registration.Module is { State: not SharpLinkDynamicModuleState.Running })
                return;
            Volatile.Write(ref cell.Automatic, new AutomaticPreparation(site));
            if (!_automaticPreparationStarted)
            {
                _automaticPreparationStarted = true;
                using var flow = ExecutionContext.IsFlowSuppressed() ? default : ExecutionContext.SuppressFlow();
                TrackFrameworkTask(Task.Run(RunAutomaticPreparationAsync), "AutoPrepareNewConnections");
                return;
            }
        }
        // Include arrivals since the shared preparation snapshot.
        PulseRemoteContractWaiters();
    }

    internal PreparedContractSite? GetAutomaticSiteForTesting<T>() where T : IService
        => Volatile.Read(ref _assemblyRegistry.ResolvePreparedLocalRegistration(typeof(T)).ContractPreparationState.Automatic)?.Site;

    // One worker writes these fields. Neither a rejected manifest nor a backoff
    // should keep a retired Session alive or affect a different contract.
    internal sealed class AutomaticPreparation(PreparedContractSite site)
    {
        internal PreparedContractSite Site { get; } = site;
        private WeakReference<ClientConnection>[]? _failedPeers;
        private WeakReference<object>? _rejectedManifest;
        private int _delayMilliseconds;
        internal RpcDeadline RetryAt { get; private set; }

        internal void Reset()
        {
            _failedPeers = null;
            _rejectedManifest = null;
            _delayMilliseconds = 0;
            RetryAt = default;
        }

        internal bool IsDue(ClientConnection[] peers, object manifest, TimeProvider clock)
        {
            if (_failedPeers is null)
                return true;
            if (_failedPeers.Length != peers.Length ||
                !Array.TrueForAll(_failedPeers, weak => weak.TryGetTarget(out var peer) && Array.IndexOf(peers, peer) >= 0))
            {
                Reset();
                return true;
            }
            if (_rejectedManifest is not null)
                return !_rejectedManifest.TryGetTarget(out var prior) || !ReferenceEquals(prior, manifest);
            return !RetryAt.HasValue || RetryAt.IsExpired(clock);
        }

        internal void Defer(ClientConnection[] peers, TimeProvider clock, object? rejectedManifest)
        {
            _failedPeers ??= Array.ConvertAll(peers, static peer => new WeakReference<ClientConnection>(peer));
            if (rejectedManifest is not null)
            {
                _rejectedManifest = new(rejectedManifest);
                RetryAt = default;
                _delayMilliseconds = 0;
                return;
            }
            _rejectedManifest = null;
            _delayMilliseconds = _delayMilliseconds == 0 ? 250 : Math.Min(30_000, _delayMilliseconds * 2);
            RetryAt = RpcDeadline.Create(TimeSpan.FromMilliseconds(_delayMilliseconds), clock);
        }
    }

    private async Task RunAutomaticPreparationAsync()
    {
        var ct = _shutdownCts.Token;
        var clock = _runtimeContext.TimeProvider;
        try
        {
            while (!ct.IsCancellationRequested && Volatile.Read(ref _stopStarted) == 0)
            {
                try
                {
                    // Capture before scanning so a concurrent change wakes us, even
                    // when a replacement has the same endpoint and readiness counts.
                    var changed = Volatile.Read(ref _remoteContractChanged).Task;
                    var next = await PrepareNewConnectionsAsync(ct).ConfigureAwait(false);
                    if (!next.HasValue)
                        await changed.WaitAsync(ct).ConfigureAwait(false);
                    else
                        _ = await SharpLinkTimer.WaitAsync(changed, next, clock, ct).ConfigureAwait(false);
                }
                catch (Exception error) when (!ct.IsCancellationRequested &&
                    error is not OutOfMemoryException and not StackOverflowException)
                {
                    // Even the scheduler's custom clock can fail. Avoid a hot loop
                    // and retry with a fresh snapshot after a system-clock delay.
                    await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    // Keep snapshots out of the idle wait. Each Session admits just one binding
    // operation at a time, so process opted-in contracts serially across the client.
    private async Task<RpcDeadline> PrepareNewConnectionsAsync(CancellationToken ct)
    {
        var clock = _runtimeContext.TimeProvider;
        var next = default(RpcDeadline);
        ClientConnection[]? connections = null;
        foreach (var registration in _assemblyRegistry.CaptureProxySnapshot().Values)
        {
            if (ct.IsCancellationRequested || Volatile.Read(ref _stopStarted) != 0)
                break;
            var cell = registration.ContractPreparationState;
            if (Volatile.Read(ref cell.Automatic) is not { } automatic ||
                registration.Module is { State: not SharpLinkDynamicModuleState.Running })
                continue;
            // A preceding contract may have awaited a Bind across topology changes.
            // Eligibility, preparation and retry must describe the same physical peers.
            connections ??= CaptureReadyPreparationConnections();
            if (connections.Length is 0 or > ContractPreparation.MaximumCohortSize)
                return default;
            var prepared = Volatile.Read(ref cell.Get().BalancedReady);
            if (prepared is null || Array.TrueForAll(connections, prepared.ContainsConnection))
            {
                automatic.Reset();
                continue;
            }
            var manifest = Volatile.Read(ref _remoteContractManifestSnapshot);
            if (automatic.IsDue(connections, manifest, clock))
            {
                try
                {
                    await automatic.Site.PrepareAutomaticAsync(connections, manifest, ct).ConfigureAwait(false);
                    automatic.Reset();
                }
                catch (Exception error) when (error is not OutOfMemoryException and not StackOverflowException)
                {
                    var incompatible = error is SharpLinkException { Code: SharpLinkErrorCode.FailedPrecondition };
                    automatic.Defer(connections, clock, incompatible ? manifest : null);
                }
                connections = null;
            }
            if (automatic.RetryAt.HasValue &&
                (!next.HasValue || automatic.RetryAt.IsEarlierOrEqual(next, clock.GetTimestamp())))
                next = automatic.RetryAt;
        }
        return next;
    }
}
