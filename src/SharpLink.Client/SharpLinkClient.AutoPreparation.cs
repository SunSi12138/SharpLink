namespace SharpLink.Client;

internal sealed partial class SharpLinkClient
{
    private bool _automaticPreparationStarted;

    private void EnableAutomaticPreparation(ClientProxyRegistration registration)
    {
        var cell = registration.ContractPreparationState;
        if (Volatile.Read(ref cell.AutomaticSite) is not null)
            return;

        // Keep neither the user's generated service nor its per-call metadata alive.
        // A new local registration gets a different cell, even if its hash is unchanged.
        var site = new PreparedContractSite(this, registration, null, cell.Get(), balancePreparedEndpoints: true);
        lock (_poolGate)
        {
            if (_poolStopping || Volatile.Read(ref _stopStarted) != 0 || cell.AutomaticSite is not null)
                return;
            Volatile.Write(ref cell.AutomaticSite, site);
            if (!_automaticPreparationStarted)
            {
                _automaticPreparationStarted = true;
                using var flow = ExecutionContext.IsFlowSuppressed() ? default : ExecutionContext.SuppressFlow();
                TrackFrameworkTask(Task.Run(RunAutomaticPreparationAsync), "AutoPrepareNewConnections");
                return;
            }
        }
        // Include any arrivals between the explicit Prepare snapshot and this opt-in.
        PulseRemoteContractWaiters();
    }

    internal PreparedContractSite? GetAutomaticSiteForTesting<T>() where T : IService
        => Volatile.Read(ref _assemblyRegistry.ResolvePreparedLocalRegistration(typeof(T)).ContractPreparationState.AutomaticSite);

    private async Task RunAutomaticPreparationAsync()
    {
        var ct = _shutdownCts.Token;
        var retryMilliseconds = 250;
        try
        {
            while (!ct.IsCancellationRequested && Volatile.Read(ref _stopStarted) == 0)
            {
                // This signal also covers changes of physical identity with unchanged
                // readiness counts. Capture before scanning so a concurrent change wakes us.
                var changed = Volatile.Read(ref _remoteContractChanged).Task;
                if (await PrepareNewConnectionsAsync(ct).ConfigureAwait(false))
                {
                    var delay = TimeSpan.FromMilliseconds(retryMilliseconds);
                    retryMilliseconds = Math.Min(30_000, retryMilliseconds * 2);
                    await WaitForAutomaticRetryAsync(changed, delay, ct).ConfigureAwait(false);
                }
                else
                {
                    retryMilliseconds = 250;
                    await changed.WaitAsync(ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private async Task WaitForAutomaticRetryAsync(Task changed, TimeSpan delay, CancellationToken ct)
    {
        try { await changed.WaitAsync(delay, _runtimeContext.TimeProvider, ct).ConfigureAwait(false); }
        catch (TimeoutException) { }
        catch (Exception error) when (!ct.IsCancellationRequested &&
            error is not OutOfMemoryException and not StackOverflowException)
        {
            // A failing TimeProvider must not kill the only worker or spin without a timer.
            await Task.Delay(delay, ct).ConfigureAwait(false);
        }
    }

    // Keep snapshots out of the idle wait. Each Session admits just one binding
    // operation at a time, so process opted-in contracts serially across the client.
    private async Task<bool> PrepareNewConnectionsAsync(CancellationToken ct)
    {
        var connections = CaptureReadyPreparationConnections();
        if (connections.Length is 0 or > ContractPreparation.MaximumCohortSize)
            return false;
        var retry = false;
        foreach (var registration in _assemblyRegistry.CaptureProxySnapshot().Values)
        {
            if (ct.IsCancellationRequested || Volatile.Read(ref _stopStarted) != 0)
                break;
            var cell = registration.ContractPreparationState;
            if (Volatile.Read(ref cell.AutomaticSite) is not { } site ||
                registration.Module is { State: not SharpLinkDynamicModuleState.Running })
                continue;
            var prepared = Volatile.Read(ref cell.Get().BalancedReady);
            if (prepared is null || Array.TrueForAll(connections, prepared.ContainsConnection))
                continue;
            try
            {
                // Share the bounded Prepare operation, including its rollback and
                // final Session validation. No RPC waits for the background pass.
                await site.PrepareAsync(RpcSession.ContractBindingTimeout, ct).ConfigureAwait(false);
            }
            catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.FailedPrecondition)
            {
                // A different manifest or a topology change will wake the loop.
            }
            catch (Exception error) when (error is not OutOfMemoryException and not StackOverflowException)
            {
                retry = true;
            }
        }
        return retry;
    }
}
