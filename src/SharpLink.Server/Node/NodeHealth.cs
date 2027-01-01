namespace SharpLink;

internal enum NodeHealthStage { Ready, Node, Endpoint, Service, Target, Probe, ProbeTimeout }

public sealed partial class SharpLinkNode
{
    // Read the active catalog, not the original host plan. Withdrawal and replacement
    // publish under the same gate. Never activate a service just to test publication.
    internal NodeHealthStage CheckLocalHealth((string Endpoint, Type? Contract)[] requirements)
        => CheckReadiness(requirements, null, out _, out _);

    internal NodeHealthStage CheckReadiness((string Endpoint, Type? Contract)[] requirements,
        string? target, out RpcTarget? selected, out long revision)
    {
        selected = null;
        revision = 0;
        // A clock callback can withdraw a service or stop the node. Sample it
        // before checking any prerequisite, and share the instant across the
        // callback entries and target sessions in this catalog revision.
        var timed = target != null ||
            requirements.Any(r => _endpoints.TryGetValue(r.Endpoint, out var entry) && entry.Dial != null);
        DateTimeOffset? now = timed && !ReferenceEquals(Clock, TimeProvider.System) ? Clock.GetUtcNow() : null;
        lock (_gate)
        {
            if (_state != NodeState.Running || Fault != null) return NodeHealthStage.Node;
            if (timed) now ??= TimeProvider.System.GetUtcNow();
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
            if (target != null)
            {
                if (!_targets.TryGetValue(target, out selected)) return NodeHealthStage.Target;
                revision = selected.Version;
                if (!selected.Current.Status(revision, now).IsReady) return NodeHealthStage.Target;
            }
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
        return _deadline.IsEarlierOrEqual(deadline, now) ? _deadline with { Source = deadline.Source } : deadline;
    }
}
