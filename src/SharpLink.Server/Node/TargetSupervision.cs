namespace SharpLink;

internal sealed partial class TargetSet
{
    internal TargetPool Pool => pool;
    private readonly TargetPool.Capacity _capacity = new(pool, options);
    private int _expired;

    internal void Publish() => _capacity.Publish();

    internal void Start(bool initial = false, DeadlineCancellation? change = null)
    {
        if (initial) Publish();
        else _capacity.ReserveCandidate();
        _workers = RunAsync(change);
    }

    private async Task RunAsync(DeadlineCancellation? change)
    {
        // Expiring the snapshot ends its workers but leaves the registration
        // able to accept another resolver result.
        using var lifetime = expires.HasValue ? CancellationTokenSource.CreateLinkedTokenSource(_stop.Token) : null;
        var token = lifetime?.Token ?? _stop.Token;
        var workers = new List<Task>();
        if (lifetime != null) workers.Add(ExpireAsync(lifetime));
        // ExpireAsync samples the clock and arms a timer synchronously. Keep
        // that worker in retirement even if its setup cancelled the change.
        // An empty replacement is ready only after its expiry timer has
        // started. A synchronous monitor failure already owns the receipt.
        if (options.Endpoints.Count == 0) _publication.TrySetResult(null);
        var endpoints = change is { CancellationPending: true } || Volatile.Read(ref _expired) != 0
            ? Array.Empty<string>() : options.Endpoints;
        change = null; // Supervision must not retain the writer after publication.
        foreach (var name in endpoints)
        {
            var circuit = options.DialFailureThreshold == 0 ? null : new TargetDialCircuit(options, node.Clock);
            for (var i = 0; i < options.SessionsPerEndpoint; i++)
                workers.Add(Task.Run(() => SuperviseAsync(name, circuit, token)));
        }
        await Task.WhenAll(workers).ConfigureAwait(false);
    }

    private async Task ExpireAsync(CancellationTokenSource lifetime)
    {
        Exception? failure = null;
        try
        {
            while (true)
            {
                var remaining = expires!.Value - node.Clock.GetUtcNow();
                if (remaining <= TimeSpan.Zero) break;
                var slice = TimeSpan.FromDays(30);
                await Task.Delay(remaining > slice ? slice : remaining, node.Clock, lifetime.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { return; }
        catch (Exception error) { failure = error; }

        Volatile.Write(ref _expired, 1);
        _capacity.Retire();
        var preparing = _publication.TrySetResult(failure);
        await lifetime.CancelAsync().ConfigureAwait(false);
        node.SessionsChanged();
        // After readiness the writer can no longer observe a monitor fault.
        // Stop the published workers and report it through physical retirement.
        if (!preparing && failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
    }

    private async Task SuperviseAsync(string name, TargetDialCircuit? circuit, CancellationToken token)
    {
        var delay = 25;
        try
        {
            while (!token.IsCancellationRequested && !Expired)
            {
                var generation = circuit == null ? 0 : await circuit.EnterAsync(token).ConfigureAwait(false);
                if (!await _capacity.AcquireAsync(name, token).ConfigureAwait(false)) return;
                try
                {
                    if (circuit != null && !circuit.IsCurrent(generation)) continue;
                    if (await RunSessionAsync(name, circuit, generation, token).ConfigureAwait(false)) delay = 25;
                }
                finally { _capacity.Release(name); }
                await Task.Delay(TimeSpan.FromMilliseconds(Random.Shared.Next(delay, delay * 2)), node.Clock, token)
                    .ConfigureAwait(false);
                delay = Math.Min(5000, delay * 2);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private async Task<bool> RunSessionAsync(string name, TargetDialCircuit? circuit, long generation, CancellationToken token)
    {
        PeerSession? peer = null;
        bool? outcome = false;
        try
        {
            Task<PeerSession> dial;
            try { dial = node.OpenSessionAsync(name, pool, token); }
            catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.ResourceExhausted)
            {
                // Rejected locally before a dial was scheduled.
                outcome = null;
                return false;
            }
            peer = await dial.ConfigureAwait(false);
            while (Eligible(peer) && !Expired && !token.IsCancellationRequested)
            {
                // Join all the observers even on cancellation. A later
                // contract can fail while earlier exchanges are in flight.
                var routes = await Task.WhenAll(requirements[name].Select(view => peer.RequireBindingAsync(view, token)))
                    .ConfigureAwait(false);
                if (!Eligible(peer) || Expired || token.IsCancellationRequested) break;
                if (routes.Any(r => r.Retired)) continue;
                _ready[peer] = routes;
                if (outcome != true)
                {
                    outcome = true;
                    circuit?.Complete(generation, true);
                }
                node.SessionsChanged();
                if (Status(0).IsReady) _publication.TrySetResult(null);
                while (Eligible(peer) && !Expired && !routes.Any(r => r.Retired))
                    await Task.Delay(TimeSpan.FromMilliseconds(50), node.Clock, token).ConfigureAwait(false);
                _ready.TryRemove(peer, out _);
            }
        }
        catch (Exception) when (token.IsCancellationRequested) { }
        catch (Exception error) { System.Diagnostics.Trace.TraceInformation("Dial failed: {0}", error.GetType().Name); }
        finally
        {
            if (outcome != true) circuit?.Complete(generation, token.IsCancellationRequested ? null : outcome);
            if (peer != null) await DrainPeerAsync(peer, token).ConfigureAwait(false);
        }
        return outcome == true;
    }

    private async Task DrainPeerAsync(PeerSession peer, CancellationToken token)
    {
        _ready.TryRemove(peer, out _);
        pool.StartDrain();
        try
        {
            try
            {
                await peer.DrainAsync().WaitAsync(node.Limits.CallTimeout, node.Clock, _discard.Token)
                    .ConfigureAwait(false);
            }
            catch (Exception) { peer.Abort(); }
            try { await peer.Completion.ConfigureAwait(false); }
            catch (Exception error)
            {
                System.Diagnostics.Trace.TraceError("Target peer cleanup failed for {0}: {1}", peer.EndpointName, error.GetType().Name);
                if (token.IsCancellationRequested) throw;
            }
        }
        finally { pool.EndDrain(); }
    }
}
