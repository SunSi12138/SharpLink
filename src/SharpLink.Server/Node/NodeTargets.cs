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
    internal bool CanSubmit(RpcTarget target, BoundRoutes[] cohort, PeerSession selected, IRequestSubmission? submission)
    {
        lock (_gate)
            return _state == NodeState.Running && target.Removed == null &&
                target.Current.MeetsMinimum(cohort.Where(r => !r.Retired).Select(r => r.Session), selected) &&
                submission?.TrySubmit() != false;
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
        // The dialer's handshake requirements continue to apply after
        // Invalidate. They belong only to sessions of that particular dialer.
        var views = names.ToDictionary(name => name, name =>
            contracts.Concat(_endpoints[name].RequiredContracts ?? []).Distinct().Select(type =>
            {
                var (contract, _) = ResolveContract(type);
                return new ContractView(contract.ContractId, default, contract.Methods);
            }).ToArray(), StringComparer.Ordinal);
        return new(this, options with { Endpoints = names, RequiredContracts = contracts }, views, expires, _stopping.Token);
    }

    internal TargetChange BeginTargetChange(RpcTarget target, long? expectedRevision)
    {
        lock (_gate)
        {
            if (target.Removed != null || expectedRevision.HasValue && expectedRevision != target.Version)
                throw Conflict();
            CheckMutable(default);
            return target.Current.TrackChange(target.Version);
        }
    }

    internal ChangeReceipt PublishTarget(RpcTarget target, long? revision, TargetSet? candidate, long? sourceRevision,
        CancellationToken token)
    {
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            if (revision.HasValue && target.Revision != revision) throw Conflict();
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

    internal bool CanSubmit(BoundRoutes[] cohort, PeerSession selected, IRequestSubmission? submission)
        => _node.CanSubmit(this, cohort, selected, submission);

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
    public async ValueTask<ChangeReceipt> ReplaceAsync(NodeTargetOptions options, TimeSpan timeout,
        long? expectedRevision = null, CancellationToken cancellationToken = default)
        => (await ChangeAsync(options, null, timeout, expectedRevision, cancellationToken).ConfigureAwait(false))!;

    /// <summary>Ignores stale resolver results. Resolution failure leaves the unexpired snapshot intact.</summary>
    public ValueTask<ChangeReceipt?> RefreshAsync(Func<CancellationToken, ValueTask<NodeTargetResolution>> resolver,
        TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(resolver);
        return ChangeAsync(null, resolver, timeout, null, cancellationToken);
    }

    private async ValueTask<ChangeReceipt?> ChangeAsync(NodeTargetOptions? options,
        Func<CancellationToken, ValueTask<NodeTargetResolution>>? resolver, TimeSpan timeout,
        long? expectedRevision, CancellationToken cancellationToken)
    {
        if (timeout != Timeout.InfiniteTimeSpan)
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero);
        cancellationToken.ThrowIfCancellationRequested();
        using var change = _node.BeginTargetChange(this, expectedRevision);
        var deadline = timeout == Timeout.InfiniteTimeSpan ? default : RpcDeadline.Create(timeout, _node.Clock);
        using var limit = new DeadlineCancellation(timeout, _node.Clock, cancellationToken, change.Lifetime,
            separateWait: resolver != null);
        var token = limit.Token;
        TargetSet? next = null;
        try
        {
            NodeTargetResolution? snapshot = null;
            if (resolver != null)
            {
                // A resolver may block synchronously or ignore cancellation. Only the
                // observer publishes, and the old revision owns any physical tail.
                var pending = Task.Run(async () => await resolver(token).ConfigureAwait(false), token);
                try { snapshot = await pending.WaitAsync(limit.WaitToken).ConfigureAwait(false); }
                catch
                {
                    change.Tail = ObserveAsync(pending);
                    throw;
                }
                token.ThrowIfCancellationRequested();
                if (snapshot.Revision <= Volatile.Read(ref SourceRevision)) return null;
                options = snapshot.Options;
            }
            if (deadline.IsExpired(_node.Clock)) throw new TimeoutException("Target change timed out.");
            token.ThrowIfCancellationRequested();
            next = _node.PrepareTarget(options!, snapshot?.ExpiresAt);
            next.Start();
            await next.WaitForPublicationAsync(token).ConfigureAwait(false);
            if (deadline.IsExpired(_node.Clock)) throw new TimeoutException("Target change timed out.");
            var receipt = _node.PublishTarget(this, change.Revision, next, snapshot?.Revision, token);
            next = null; // Ownership moved to this target.
            return receipt;
        }
        catch (OperationCanceledException) when (change.Lifetime.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        { throw new RpcChangeException(RpcChangeCode.Conflict, "The target revision was retired."); }
        catch (OperationCanceledException) when (limit.TimedOut && !cancellationToken.IsCancellationRequested)
        { throw new TimeoutException("Target change timed out."); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        { throw new OperationCanceledException(cancellationToken); }
        finally
        {
            if (next != null) change.Tail = next.Retire(unpublished: true).WhenReleased;
        }

        static async Task ObserveAsync(Task work)
        {
            try { await work.ConfigureAwait(false); }
            catch (Exception) { /* The observer already chose the outcome. */ }
        }
    }

    /// <summary>Closes this target to new calls and starts retiring its pool.</summary>
    public ValueTask<ChangeReceipt> RemoveAsync(long? expectedRevision = null, CancellationToken cancellationToken = default)
        => new(_node.PublishTarget(this, expectedRevision ?? Revision, null, null, cancellationToken));

    /// <inheritdoc />
    public async ValueTask DisposeAsync() => await (await RemoveAsync().ConfigureAwait(false)).Retirement.WhenReleased.ConfigureAwait(false);
}

// Complete the observer promptly on cancellation, but keep physical cleanup
// visible to the displaced revision, including work that has not returned yet.
internal sealed class TargetChange(long revision, CancellationToken lifetime) : IDisposable
{
    private readonly TaskCompletionSource<Task> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal long Revision => revision;
    internal CancellationToken Lifetime => lifetime;
    internal Task Released => _completion.Task.Unwrap();
    internal Task Tail { get; set; } = Task.CompletedTask;
    public void Dispose() => _completion.TrySetResult(Tail);
}

internal sealed class TargetSet(SharpLinkNode node, NodeTargetOptions options,
    Dictionary<string, ContractView[]> requirements, DateTimeOffset? expires, CancellationToken stopping)
{
    private readonly CancellationTokenSource _stop = CancellationTokenSource.CreateLinkedTokenSource(stopping);
    private readonly ConcurrentDictionary<PeerSession, BoundRoutes[]> _ready = [];
    private readonly DrainCounter _drain = new();
    private Task _workers = Task.CompletedTask;
    private int _retired;
    private readonly CancellationTokenSource _discard = new();
    private readonly List<Task> _changes = [];

    // Registration and displacement are serialized by the node gate. Once
    // retired, this list is closed and can be awaited outside the gate.
    internal TargetChange TrackChange(long revision)
    {
        var change = new TargetChange(revision, _stop.Token);
        _changes.RemoveAll(task => task.IsCompletedSuccessfully);
        _changes.Add(change.Released);
        return change;
    }

    internal readonly TaskCompletionSource Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal bool Expired => expires <= node.Clock.GetUtcNow();
    internal bool CanPublish => options.Endpoints.Count == 0 || Status(0).IsReady;

    internal async Task WaitForPublicationAsync(CancellationToken token)
    {
        if (options.Endpoints.Count == 0) return;
        if (expires is not { } expiry)
        {
            await Ready.Task.WaitAsync(token).ConfigureAwait(false);
            return;
        }
        while (true)
        {
            var remaining = expiry - node.Clock.GetUtcNow();
            if (remaining <= TimeSpan.Zero) throw new RpcChangeException(RpcChangeCode.Conflict, "Target snapshot expired.");
            var slice = TimeSpan.FromDays(30);
            try
            {
                await Ready.Task.WaitAsync(remaining > slice ? slice : remaining, node.Clock, token).ConfigureAwait(false);
                return;
            }
            catch (TimeoutException) { /* Recheck wall-clock expiry after the timer fires. */ }
        }
    }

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
        var contracts = requirements[name];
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
                    // Join all the observers even on cancellation. A later
                    // contract can fail while earlier exchanges are in flight.
                    var routes = await Task.WhenAll(contracts.Select(view => peer.RequireBindingAsync(view, token)))
                        .ConfigureAwait(false);
                    if (!Eligible(peer)) break;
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
                    try
                    {
                        await peer.DrainAsync().WaitAsync(node.Limits.CallTimeout, node.Clock, _discard.Token)
                            .ConfigureAwait(false);
                    }
                    catch (Exception) { peer.Abort(); }
                    try { await peer.Completion.ConfigureAwait(false); }
                    catch (Exception error)
                    {
                        System.Diagnostics.Trace.TraceError("Target peer cleanup failed for {0}: {1}", name, error.GetType().Name);
                        if (token.IsCancellationRequested) throw;
                    }
                }
            }
            if (token.IsCancellationRequested) return;
            try { await Task.Delay(TimeSpan.FromMilliseconds(Random.Shared.Next(delay, delay * 2)), node.Clock, token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            delay = Math.Min(5000, delay * 2);
        }
    }

    internal Retirement Retire(bool unpublished = false)
    {
        // Failed candidates have no submitted target work to drain. Abort even
        // if a half-open peer never answers GoAway and the clock is frozen.
        if (Interlocked.Exchange(ref _retired, 1) == 0) _ = Task.Run(async () =>
        {
            Ready.TrySetCanceled();
            try
            {
                if (unpublished) _discard.Cancel();
                await Task.WhenAll(_changes.Append(_workers).Append(_stop.CancelAsync())).ConfigureAwait(false);
                _drain.Completion.TrySetResult();
            }
            catch (Exception error) { _drain.Completion.TrySetException(error); }
            finally { _stop.Dispose(); _discard.Dispose(); }
        });
        return new([_drain], node.Clock);
    }
}
