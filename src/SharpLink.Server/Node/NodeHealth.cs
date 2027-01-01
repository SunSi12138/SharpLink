namespace SharpLink;

internal enum NodeHealthStage { Ready, Node, Endpoint, Service, Target, Probe, ProbeTimeout }

public sealed partial class SharpLinkNode
{
    // Read the active catalog, not the original host plan. Withdrawal and replacement
    // publish under the same gate. Never activate a service just to test publication.
    internal NodeHealthStage CheckLocalHealth((string Endpoint, Type? Contract)[] requirements)
    {
        // A dialed callback entry can have an expiring identity. An application
        // clock may stop the node, so finish that callback before taking the snapshot.
        DateTimeOffset? now = !ReferenceEquals(Clock, TimeProvider.System) &&
            requirements.Any(r => _endpoints.TryGetValue(r.Endpoint, out var entry) && entry.Dial != null)
            ? Clock.GetUtcNow() : null;
        lock (_gate)
        {
            if (_state != NodeState.Running || Fault != null) return NodeHealthStage.Node;
            foreach (var (name, _) in requirements)
            {
                if (!_endpoints.TryGetValue(name, out var endpoint) || endpoint.OutboundOnly ||
                    endpoint.Listen != null && !_listeners.ContainsKey(name) ||
                    endpoint.Dial != null && !_sessions.Values.Any(s => s.EndpointName == name && s.CanReceive && s.IsActiveAt(now)))
                    return NodeHealthStage.Endpoint;
            }
            foreach (var (name, contract) in requirements)
                if (contract != null && !_directory.Any(pair => pair.Value.Exposure.Endpoints.Contains(name) &&
                    pair.Value.Primary[pair.Key].Contract.ContractType == contract))
                    return NodeHealthStage.Service;
            return NodeHealthStage.Ready;
        }
    }

    internal async Task<NodeHealthStage> ProbeAsync<T>(RpcTarget target, TimeSpan timeout,
        Func<T, CancellationToken, ValueTask<bool>> probe, CancellationToken cancellationToken) where T : class, IService
    {
        CancellationToken stopping;
        lock (_gate)
        {
            if (_state != NodeState.Running) return NodeHealthStage.Node;
            stopping = _stopping.Token;
        }
        var scope = new NodeHealthProbe(Clock, timeout);
        using var limit = new DeadlineCancellation(timeout, Clock, cancellationToken, stopping, separateWait: true);
        var token = limit.Token;
        // The delegate can block synchronously or ignore cancellation. Bound the
        // observer independently, and consume any late fault inside the worker.
        var pending = Task.Run(async () =>
        {
            try
            {
                var proxy = PeerChannel.Create<T>(this, () => target.Current.SelectSessions(), null, target, probe: scope);
                return await probe(proxy.Service, token).ConfigureAwait(false);
            }
            catch (Exception) { return false; }
        }, token);
        bool healthy;
        try { healthy = await pending.WaitAsync(limit.WaitToken).ConfigureAwait(false); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { healthy = false; }
        finally { scope.Close(); }
        cancellationToken.ThrowIfCancellationRequested();
        if (State != NodeState.Running) return NodeHealthStage.Node;
        if (limit.TimedOut || scope.Expired) return NodeHealthStage.ProbeTimeout;
        return healthy ? NodeHealthStage.Ready : NodeHealthStage.Probe;
    }
}

internal sealed class NodeHealthProbe(TimeProvider clock, TimeSpan timeout)
{
    private readonly RpcDeadline _deadline = RpcDeadline.Create(timeout, clock);
    private volatile bool _closed;
    internal bool Expired => _deadline.IsExpired(clock);
    internal void Close() => _closed = true;

    internal RpcDeadline Limit(RpcDeadline deadline)
    {
        if (_closed) throw new InvalidOperationException("The health probe has ended.");
        var now = clock.GetTimestamp();
        if (_deadline.IsExpired(now)) throw PeerSession.Deadline();
        return _deadline.IsEarlierOrEqual(deadline, now) ? _deadline : deadline;
    }
}
