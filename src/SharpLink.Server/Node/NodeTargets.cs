using System.Diagnostics.CodeAnalysis;

namespace SharpLink;

/// <summary>Complete target snapshot. Endpoint names refer to independently configured local dialers.</summary>
public sealed record NodeTargetOptions(IReadOnlyList<string> Endpoints)
{
    /// <summary>Concurrent sessions to maintain for each distinct dialer.</summary>
    public int SessionsPerEndpoint { get; init; } = 1;
    /// <summary>Minimum number of different dialers with an eligible session.</summary>
    public int MinimumReadyEndpoints { get; init; } = 1;
    /// <summary>Minimum total eligible sessions.</summary>
    public int MinimumReadySessions { get; init; } = 1;
    /// <summary>Allow selection below the readiness threshold.</summary>
    public bool AllowDegraded { get; init; }
    /// <summary>Optional exact remote subject.</summary>
    public string? PeerId { get; init; }
    /// <summary>Exact tenant when a subject or tenant is specified.</summary>
    public string? TenantId { get; init; }
    /// <summary>Optional scope required on every selected session.</summary>
    public string? RequiredScope { get; init; }
    /// <summary>Contracts which must successfully bind before a session becomes eligible.</summary>
    public IReadOnlyList<Type> RequiredContracts { get; init; } = [];
}

/// <summary>Complete resolver output with an ordered source revision and optional expiry.</summary>
public sealed record NodeTargetResolution(long Revision, NodeTargetOptions Options, DateTimeOffset? ExpiresAt = null);

/// <summary>Readiness counts are computed from distinct configured endpoints and live sessions independently.</summary>
public readonly record struct NodeTargetStatus(int ReadyEndpoints, int ReadySessions, bool IsReady, long Revision);

public sealed partial class SharpLinkNode
{
    private readonly Dictionary<string, RpcTarget> _targets = new(StringComparer.Ordinal);

    /// <summary>Publishes a named target and starts supervision without blocking local startup on remote readiness.</summary>
    public ValueTask<RpcTarget> CreateTargetAsync(string name, NodeTargetOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var set = PrepareTarget(options, null);
        lock (_gate)
        {
            if (cancellationToken.IsCancellationRequested || _state != NodeState.Running || _targets.ContainsKey(name))
            {
                set.Retire();
                cancellationToken.ThrowIfCancellationRequested();
                if (_state != NodeState.Running) throw new RpcChangeException(RpcChangeCode.InvalidState, "Start the node first.");
                throw new RpcChangeException(RpcChangeCode.AlreadyExists, "Duplicate target name.");
            }
            var target = new RpcTarget(this, name, set);
            _targets.Add(name, target);
            set.Start();
            return new(target);
        }
    }

    /// <summary>Gets the registered target with this exact name.</summary>
    public RpcTarget GetTarget(string name)
        => TryGetTarget(name, out var target) ? target : throw new KeyNotFoundException(name);

    /// <summary>Looks up an active local target registration.</summary>
    public bool TryGetTarget(string name, [NotNullWhen(true)] out RpcTarget? target)
    {
        lock (_gate) return _targets.TryGetValue(name, out target);
    }

    // Serialize final eligibility with replacement/removal. Selection and serialization
    // may have happened much earlier, before the writer acquired its transport turn.
    internal bool CanSubmit(RpcTarget target, BoundRoutes[] cohort, PeerSession selected)
    {
        lock (_gate)
            return _state == NodeState.Running && target.Removed == null &&
                target.Current.MeetsMinimum(cohort.Where(r => !r.Retired).Select(r => r.Session), selected);
    }

    internal TargetSet PrepareTarget(NodeTargetOptions options, DateTimeOffset? expires)
    {
        ArgumentNullException.ThrowIfNull(options);
        var names = options.Endpoints.ToArray();
        var contracts = options.RequiredContracts.ToArray();
        if (names.Distinct(StringComparer.Ordinal).Count() != names.Length ||
            names.Any(name => !_endpoints.TryGetValue(name, out var endpoint) || endpoint.Dial == null) ||
            options.SessionsPerEndpoint < 1 || options.MinimumReadyEndpoints < 1 || options.MinimumReadySessions < 1 ||
            (long)names.Length * options.SessionsPerEndpoint > Limits.MaxSessions ||
            names.Length > 0 && (options.MinimumReadyEndpoints > names.Length ||
                options.MinimumReadySessions > names.Length * options.SessionsPerEndpoint))
            throw new ArgumentException("Unknown, duplicate or unsatisfiable target endpoints.", nameof(options));
        var views = contracts.Select(type =>
        {
            var (contract, _) = ResolveContract(type);
            return new ContractView(contract.ContractId, default, contract.Methods);
        }).ToArray();
        return new(this, options with { Endpoints = names, RequiredContracts = contracts }, views, expires, _stopping.Token);
    }

    internal ChangeReceipt PublishTarget(RpcTarget target, long revision, TargetSet? candidate, long? sourceRevision,
        CancellationToken token)
    {
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            if (target.Revision != revision) throw Conflict();
            if (candidate == null && target.Removed != null) return target.Removed;
            CheckMutable(token);
            if (!_targets.TryGetValue(target.Name, out var current) || current != target ||
                sourceRevision.HasValue && sourceRevision.Value <= target.SourceRevision) throw Conflict();
            var old = target.Current;
            if (candidate != null)
            {
                if (candidate.Expired || !candidate.CanPublish) throw Conflict();
                target.Current = candidate;
                if (sourceRevision.HasValue) target.SourceRevision = sourceRevision.Value;
            }
            else _targets.Remove(target.Name);
            var receipt = RecordChange(target.RegistrationId, ++target.Version, old.Retire());
            if (candidate == null) target.Removed = receipt;
            SessionsChanged();
            return receipt;
        }
    }
}

/// <summary>Owns one supervised set of sessions. Logical proxies follow successful replacements.</summary>
public sealed class RpcTarget : IAsyncDisposable
{
    private readonly SharpLinkNode _node;
    internal volatile TargetSet Current;
    internal long Version = 1;
    internal long SourceRevision = -1;
    internal ChangeReceipt? Removed;
    internal RpcTarget(SharpLinkNode node, string name, TargetSet current) => (_node, Name, Current) = (node, name, current);

    internal bool CanSubmit(BoundRoutes[] cohort, PeerSession selected)
        => _node.CanSubmit(this, cohort, selected);

    /// <summary>Node-local name of this target.</summary>
    public string Name { get; }
    /// <summary>Stable identity across endpoint snapshot replacements.</summary>
    public Guid RegistrationId { get; } = Guid.NewGuid();
    /// <summary>Latest successful local revision.</summary>
    public long Revision => Volatile.Read(ref Version);
    /// <summary>Current qualified session and endpoint counts.</summary>
    public NodeTargetStatus Status => Current.Status(Revision);

    /// <summary>Waits for both endpoint and session minima within a single timeout.</summary>
    public async Task WaitForReadyAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        using var limit = new CancellationTokenSource(timeout, _node.Clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(limit.Token, cancellationToken);
        try
        {
            while (!Status.IsReady)
            {
                var changed = _node.ConnectionChanges(this);
                if (!Status.IsReady) await changed.WaitAsync(linked.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        { throw new TimeoutException("Target readiness timed out."); }
    }

    /// <summary>Creates a prepared target proxy. New calls cannot escape this target's qualified session set.</summary>
    public RpcProxy<T> CreateProxy<T>(RpcProxyOptions? options = null) where T : IService
        => PeerChannel.Create<T>(_node, () => Current.SelectSessions(), options, this);

    /// <summary>Creates the default logical proxy.</summary>
    public T GetProxy<T>() where T : IService => CreateProxy<T>().Service;

    /// <summary>Warms a replacement pool, publishes on readiness and drains the old sessions.</summary>
    public ValueTask<ChangeReceipt> ReplaceAsync(NodeTargetOptions options, TimeSpan timeout,
        long? expectedRevision = null, CancellationToken cancellationToken = default)
        => ReplaceCoreAsync(options, timeout, expectedRevision ?? Revision, null, null, cancellationToken);

    /// <summary>Ignores stale resolver results. Resolution failure leaves the unexpired snapshot intact.</summary>
    public async ValueTask<ChangeReceipt?> RefreshAsync(Func<CancellationToken, ValueTask<NodeTargetResolution>> resolver,
        TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(resolver);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero);
        cancellationToken.ThrowIfCancellationRequested();
        var revision = Revision;
        var deadline = RpcDeadline.Create(timeout, _node.Clock);
        using var limit = new CancellationTokenSource(timeout, _node.Clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(limit.Token, cancellationToken);
        var token = linked.Token;
        // Even a synchronous resolver can block. Only this observer can publish
        // its result, and the candidate gets the remainder of the same budget.
        var pending = Task.Run(async () => await resolver(token).ConfigureAwait(false), token);
        try
        {
            var snapshot = await pending.WaitAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (snapshot.Revision <= Volatile.Read(ref SourceRevision)) return null;
            var remaining = deadline.GetRemaining(_node.Clock);
            if (remaining == TimeSpan.Zero) throw new TimeoutException("Target refresh timed out.");
            return await ReplaceCoreAsync(snapshot.Options, remaining, revision, snapshot.Revision, snapshot.ExpiresAt, token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        { throw new TimeoutException("Target refresh timed out."); }
        finally
        {
            if (!pending.IsCompletedSuccessfully)
                _ = pending.ContinueWith(static t => { _ = t.Exception; }, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    private async ValueTask<ChangeReceipt> ReplaceCoreAsync(NodeTargetOptions options, TimeSpan timeout, long revision,
        long? source, DateTimeOffset? expires, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var next = _node.PrepareTarget(options, expires);
        next.Start();
        try
        {
            if (options.Endpoints.Count != 0)
                await next.Ready.Task.WaitAsync(timeout, _node.Clock, token).ConfigureAwait(false);
            return _node.PublishTarget(this, revision, next, source, token);
        }
        catch { next.Retire(); throw; }
    }

    /// <summary>Closes this target to new calls and starts retiring its pool.</summary>
    public ValueTask<ChangeReceipt> RemoveAsync(long? expectedRevision = null, CancellationToken cancellationToken = default)
        => new(_node.PublishTarget(this, expectedRevision ?? Revision, null, null, cancellationToken));

    /// <inheritdoc />
    public async ValueTask DisposeAsync() => await (await RemoveAsync().ConfigureAwait(false)).Retirement.WhenReleased.ConfigureAwait(false);
}

internal sealed class TargetSet(SharpLinkNode node, NodeTargetOptions options, ContractView[] contracts,
    DateTimeOffset? expires, CancellationToken stopping)
{
    private readonly CancellationTokenSource _stop = CancellationTokenSource.CreateLinkedTokenSource(stopping);
    private readonly ConcurrentDictionary<PeerSession, BoundRoutes[]> _ready = [];
    private readonly DrainCounter _drain = new();
    private Task _workers = Task.CompletedTask;
    private int _retired;
    internal readonly TaskCompletionSource Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal bool Expired => expires <= node.Clock.GetUtcNow();
    internal bool CanPublish => options.Endpoints.Count == 0 || Status(0).IsReady;

    internal void Start()
    {
        _workers = Task.WhenAll(options.Endpoints.SelectMany(name =>
            Enumerable.Range(0, options.SessionsPerEndpoint).Select(_ => Task.Run(() => SuperviseAsync(name)))));
    }

    private bool Eligible(PeerSession session)
        => session.IsActive && session.CanInvoke && (options.PeerId == null || session.PeerId == options.PeerId) &&
           (options.PeerId == null && options.TenantId == null || session.Authentication?.TenantId == options.TenantId) &&
           (options.RequiredScope == null || session.Authentication?.HasScope(options.RequiredScope) == true);

    private PeerSession[] Snapshot() => Volatile.Read(ref _retired) != 0 || Expired || _stop.IsCancellationRequested ? [] :
        _ready.Where(pair => Eligible(pair.Key) && !pair.Value.Any(route => route.Retired)).Select(pair => pair.Key).ToArray();

    internal NodeTargetStatus Status(long revision)
    {
        var sessions = Snapshot();
        var endpoints = sessions.Select(s => s.EndpointName).Distinct(StringComparer.Ordinal).Count();
        return new(endpoints, sessions.Length, endpoints >= options.MinimumReadyEndpoints &&
            sessions.Length >= options.MinimumReadySessions, revision);
    }

    internal bool MeetsMinimum(IEnumerable<PeerSession> cohort, PeerSession? selected = null)
    {
        var eligible = Snapshot();
        var members = cohort.Where(eligible.Contains).Distinct().ToArray();
        return members.Length > 0 && (selected == null || members.Contains(selected)) &&
            (options.AllowDegraded || members.Length >= options.MinimumReadySessions &&
            members.Select(peer => peer.EndpointName).Distinct(StringComparer.Ordinal).Count() >= options.MinimumReadyEndpoints);
    }

    internal PeerSession[] SelectSessions()
    {
        var sessions = Snapshot();
        return MeetsMinimum(sessions) ? sessions : [];
    }

    private async Task SuperviseAsync(string name)
    {
        var token = _stop.Token;
        var delay = 25;
        while (!token.IsCancellationRequested && !Expired)
        {
            PeerSession? peer = null;
            try
            {
                peer = await node.OpenSessionAsync(name, token).ConfigureAwait(false);
                while (Eligible(peer) && !Expired && !token.IsCancellationRequested)
                {
                    var routes = await Task.WhenAll(contracts.Select(peer.Bind)).WaitAsync(token).ConfigureAwait(false);
                    if (!Eligible(peer)) break;
                    for (var i = 0; i < routes.Length; ++i)
                        routes[i].RequireAll(contracts[i]);
                    _ready[peer] = routes;
                    node.SessionsChanged();
                    if (Status(0).IsReady) Ready.TrySetResult();
                    delay = 25;
                    while (Eligible(peer) && !Expired && !routes.Any(r => r.Retired))
                        await Task.Delay(TimeSpan.FromMilliseconds(50), node.Clock, token).ConfigureAwait(false);
                    _ready.TryRemove(peer, out _);
                }
            }
            catch (Exception) when (token.IsCancellationRequested) { return; }
            catch (Exception error) { System.Diagnostics.Trace.TraceInformation("Dial failed: {0}", error.GetType().Name); }
            finally
            {
                if (peer != null)
                {
                    _ready.TryRemove(peer, out _);
                    try { await peer.DrainAsync().WaitAsync(node.Limits.CallTimeout, node.Clock).ConfigureAwait(false); }
                    catch (Exception) { peer.Abort(); }
                    await peer.Completion.ConfigureAwait(false);
                }
            }
            if (token.IsCancellationRequested) return;
            try { await Task.Delay(TimeSpan.FromMilliseconds(Random.Shared.Next(delay, delay * 2)), node.Clock, token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            delay = Math.Min(5000, delay * 2);
        }
    }

    internal Retirement Retire()
    {
        if (Interlocked.Exchange(ref _retired, 1) == 0) _ = Task.Run(async () =>
        {
            Ready.TrySetCanceled();
            try
            {
                await _stop.CancelAsync().ConfigureAwait(false);
                await _workers.ConfigureAwait(false);
                _drain.Completion.TrySetResult();
            }
            catch (Exception error) { _drain.Completion.TrySetException(error); }
            finally { _stop.Dispose(); }
        });
        return new([_drain]);
    }
}
