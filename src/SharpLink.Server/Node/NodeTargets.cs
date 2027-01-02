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
    /// <summary>Consecutive failed connections per endpoint before suspending dials. Zero disables the circuit.</summary>
    public int DialFailureThreshold { get; init; }
    /// <summary>Time before one probe may connect and bind, from one millisecond to one day.</summary>
    public TimeSpan CircuitOpenDuration { get; init; } = TimeSpan.FromSeconds(30);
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

public sealed partial class PeerSession
{
    // A supervised session belongs to one snapshot. It can also carry fixed
    // calls, which never take a target lease. Both paths below hold the node
    // gate, so the last return can drop the owner even after a disconnect.
    private enum TargetLease : byte { None, Call, Stream }
    private TargetSet? _attemptOwner;
    private int _targetAttempts;

    internal void TrackTargetAttempt(Lock gate, TargetSet owner, IRequestSubmission submission)
    {
        if (submission is not WireCall call) return;
        System.Diagnostics.Debug.Assert(_attemptOwner == null || _attemptOwner == owner);
        var stream = call is PeerCall peer && (peer.Method.HasClientStreams ||
            peer.Method.Kind is RpcMethodKind.ServerStreaming or RpcMethodKind.DuplexStreaming);
        owner.TrackAttempt(gate, call, call.Cancellation, stream);
        _attemptOwner = owner;
        ++_targetAttempts;
        call.Target = stream ? TargetLease.Stream : TargetLease.Call;
    }

    internal void ReturnTargetAttempt(object attempt, bool stream)
    {
        var owner = _attemptOwner!;
        if (--_targetAttempts == 0) _attemptOwner = null;
        owner.ReturnAttempt(attempt, stream);
    }

    internal bool IsActiveAt(DateTimeOffset? now) => _state == PeerSessionState.Active && !_closed.IsCancellationRequested &&
        Authentication?.IsExpiredOn(_node.Clock, now) != true;
}

public sealed partial class SharpLinkNode
{
    private readonly Dictionary<string, RpcTarget> _targets = new(StringComparer.Ordinal);

    /// <summary>Publishes a named target and starts supervision without blocking local startup on remote readiness.</summary>
    public ValueTask<RpcTarget> CreateTargetAsync(string name, NodeTargetOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var set = PrepareTarget(options, null, new TargetPool(Limits));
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
            set.Start(initial: true);
            return new(target);
        }
    }

    /// <summary>Attempts to publish a target and reports duplicate names or an invalid node state.</summary>
    public ValueTask<ChangeResult<RpcTarget>> TryCreateTargetAsync(string name, NodeTargetOptions options,
        CancellationToken cancellationToken = default)
        => ChangeResult<RpcTarget>.TryAsync(() => CreateTargetAsync(name, options, cancellationToken));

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
        using var reading = new RetryDeadline.ClockRead();
        var now = Clock.GetUtcNow();
        lock (_gate)
        {
            if (_state != NodeState.Running || target.Removed != null ||
                !target.Current.MeetsMinimum(cohort.Where(r => !r.Retired).Select(r => r.Session), selected, now) ||
                submission?.TrySubmit() == false) return false;
            if (submission != null)
            {
                selected.TrackTargetAttempt(_gate, target.Current, submission);
                target.Current.Pool.Selected();
            }
            return true;
        }
    }

    internal void ReturnTargetAttempt(PeerSession session, object attempt, bool stream)
    {
        lock (_gate) session.ReturnTargetAttempt(attempt, stream);
    }

    internal NodeTargetStatus TargetStatus(RpcTarget target)
    {
        var now = Clock.GetUtcNow();
        lock (_gate) return target.Current.Status(target.Version, now);
    }

    internal TargetSet PrepareTarget(NodeTargetOptions options, DateTimeOffset? expires, TargetPool pool)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentOutOfRangeException.ThrowIfNegative(options.DialFailureThreshold);
        if (options.CircuitOpenDuration < TimeSpan.FromMilliseconds(1) || options.CircuitOpenDuration > TimeSpan.FromDays(1))
            throw new ArgumentOutOfRangeException(nameof(options.CircuitOpenDuration));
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
        return new(this, options with { Endpoints = names, RequiredContracts = contracts }, views, expires, _stopping.Token, pool);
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
        CancellationToken token, DateTimeOffset now = default, CancellationToken caller = default)
    {
        lock (_gate)
        {
            // A later application registration can still be blocking the
            // transfer from the caller's token to the private change budget.
            caller.ThrowIfCancellationRequested();
            token.ThrowIfCancellationRequested();
            if (revision.HasValue && target.Revision != revision) throw Conflict();
            if (candidate == null && target.Removed != null) return target.Removed;
            CheckMutable(token);
            if (!_targets.TryGetValue(target.Name, out var current) || current != target ||
                sourceRevision.HasValue && sourceRevision.Value <= target.SourceRevision) throw Conflict();
            var old = target.Current;
            if (candidate != null)
            {
                if (!candidate.CanPublish(now)) throw Conflict();
                candidate.Publish();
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
    /// <summary>Local registration revision, independent of the resolver's source revision.</summary>
    public RpcChangeRevision RevisionStamp => new(_node.PublisherEpoch, RegistrationId, Revision);
    /// <summary>Current qualified session and endpoint counts.</summary>
    public NodeTargetStatus Status => _node.TargetStatus(this);
    /// <summary>Local counters across all revisions of this registration.</summary>
    public NodeTargetStatistics Statistics => Current.Pool.Statistics;

    /// <summary>Waits for both endpoint and session minima within a single timeout.</summary>
    public async Task WaitForReadyAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        using var limit = new CancellationTokenSource(timeout, _node.Clock);
        var started = _node.Clock.GetTimestamp();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(limit.Token, cancellationToken);
        try
        {
            while (!Status.IsReady)
            {
                var changed = _node.ConnectionChanges(this);
                if (!Status.IsReady) await changed.WaitAsync(linked.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        { throw new OperationCanceledException(cancellationToken); }
        catch (OperationCanceledException) when (limit.IsCancellationRequested)
        { throw new TimeoutException("Target readiness timed out."); }
        finally { Current.Pool.Waited(_node.Clock.GetElapsedTime(started)); }
    }

    /// <summary>Creates a prepared target proxy. New calls cannot escape this target's qualified session set.</summary>
    public RpcProxy<T> CreateProxy<T>(RpcProxyOptions? options = null) where T : IService
        => PeerChannel.Create<T>(_node, () => Current.SelectSessions(), options, this);

    /// <summary>Creates the default logical proxy.</summary>
    public T GetProxy<T>() where T : IService => CreateProxy<T>().Service;

    /// <summary>Warms a replacement pool, publishes on readiness and drains the old sessions.</summary>
    /// <exception cref="RpcChangeException">Warm-up capacity is unavailable, the deadline elapsed or the change was rejected.</exception>
    public async ValueTask<ChangeReceipt> ReplaceAsync(NodeTargetOptions options, TimeSpan timeout,
        long? expectedRevision = null, CancellationToken cancellationToken = default)
        => (await ChangeAsync(options, null, timeout, expectedRevision, cancellationToken).ConfigureAwait(false))!;

    /// <summary>Attempts a revision-checked pool replacement. Insufficient warm-up capacity returns
    /// Unavailable and preparation timeout returns DeadlineExceeded. Invalid arguments and caller cancellation throw.</summary>
    public ValueTask<ChangeResult<ChangeReceipt>> TryReplaceAsync(NodeTargetOptions options, TimeSpan timeout,
        long? expectedRevision = null, CancellationToken cancellationToken = default)
        => TryChangeAsync(options, null, timeout, expectedRevision, cancellationToken);

    /// <summary>Ignores stale resolver results. Resolution failure leaves the unexpired snapshot intact.</summary>
    /// <exception cref="RpcChangeException">The framework rejected the change or its deadline elapsed. Resolver exceptions propagate unchanged.</exception>
    public ValueTask<ChangeReceipt?> RefreshAsync(Func<CancellationToken, ValueTask<NodeTargetResolution>> resolver,
        TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(resolver);
        return RefreshAtAsync(resolver, timeout, null, cancellationToken);
    }

    /// <summary>Attempts a resolver refresh. Stale revisions return Conflict, insufficient warm-up capacity
    /// returns Unavailable and resolution or preparation timeout returns DeadlineExceeded.
    /// Resolver exceptions, invalid arguments and caller cancellation propagate.</summary>
    public ValueTask<ChangeResult<ChangeReceipt>> TryRefreshAsync(Func<CancellationToken, ValueTask<NodeTargetResolution>> resolver,
        TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(resolver);
        return TryChangeAsync(null, resolver, timeout, null, cancellationToken);
    }

    internal ValueTask<ChangeReceipt?> RefreshAtAsync(Func<CancellationToken, ValueTask<NodeTargetResolution>> resolver,
        TimeSpan timeout, long? expectedRevision, CancellationToken cancellationToken)
        => ChangeAsync(null, resolver, timeout, expectedRevision, cancellationToken);

    internal static void ValidateChangeTimeout(TimeSpan timeout)
    {
        if (timeout != Timeout.InfiniteTimeSpan)
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero);
    }

    // Preserve structured timeout/capacity errors and the resolver's own exceptions.
    internal ValueTask<ChangeResult<ChangeReceipt>> TryChangeAtAsync(NodeTargetOptions? options,
        Func<CancellationToken, ValueTask<NodeTargetResolution>>? resolver, TimeSpan timeout,
        RpcChangeRevision expectedChange, CancellationToken cancellationToken)
    {
        ValidateChangeTimeout(timeout);
        return expectedChange.Matches(RevisionStamp, cancellationToken)
            ? TryChangeAsync(options, resolver, timeout, expectedChange.Revision, cancellationToken)
            : new(new ChangeResult<ChangeReceipt>(null, SharpLinkNode.Conflict()));
    }

    private async ValueTask<ChangeResult<ChangeReceipt>> TryChangeAsync(NodeTargetOptions? options,
        Func<CancellationToken, ValueTask<NodeTargetResolution>>? resolver, TimeSpan timeout,
        long? expectedRevision, CancellationToken cancellationToken)
    {
        // Even a resolver's own control-plane exception belongs to the resolver.
        // A late resolver cannot change the classification of our timeout.
        RpcChangeException? resolverFailure = null;
        async ValueTask<NodeTargetResolution> Resolve(CancellationToken token)
        {
            try { return await resolver!(token).ConfigureAwait(false); }
            catch (RpcChangeException error) { resolverFailure = error; throw; }
        }

        try
        {
            var receipt = await ChangeAsync(options, resolver == null ? null : Resolve, timeout, expectedRevision,
                cancellationToken).ConfigureAwait(false);
            return receipt == null ? new(null, new RpcChangeException(RpcChangeCode.Conflict, "The resolver revision is stale."))
                : new(receipt, null);
        }
        catch (RpcChangeException error) when (!ReferenceEquals(error, resolverFailure)) { return new(null, error); }
    }

    private async ValueTask<ChangeReceipt?> ChangeAsync(NodeTargetOptions? options,
        Func<CancellationToken, ValueTask<NodeTargetResolution>>? resolver, TimeSpan timeout,
        long? expectedRevision, CancellationToken cancellationToken)
    {
        ValidateChangeTimeout(timeout);
        cancellationToken.ThrowIfCancellationRequested();
        using var change = _node.BeginTargetChange(this, expectedRevision);
        var deadline = timeout == Timeout.InfiniteTimeSpan ? default : RpcDeadline.Create(timeout, _node.Clock);
        using var limit = new DeadlineCancellation(Timeout.InfiniteTimeSpan, _node.Clock, cancellationToken,
            change.Lifetime, separateWait: resolver != null);
        var token = limit.Token;
        TargetSet? next = null;
        try
        {
            // A late timer factory must not extend either resolution or warm-up.
            if (deadline.HasValue) limit.ArmOutbound(ref deadline, _node.Clock);
            cancellationToken.ThrowIfCancellationRequested();
            token.ThrowIfCancellationRequested();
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
                cancellationToken.ThrowIfCancellationRequested();
                token.ThrowIfCancellationRequested();
                if (snapshot.Revision <= Volatile.Read(ref SourceRevision)) return null;
                options = snapshot.Options;
            }
            if (deadline.IsExpired(_node.Clock)) throw TimedOut();
            cancellationToken.ThrowIfCancellationRequested();
            token.ThrowIfCancellationRequested();
            next = _node.PrepareTarget(options!, snapshot?.ExpiresAt, Current.Pool);
            // Copying endpoint and contract lists can re-enter the node. Do
            // not reserve capacity or start dials for an obsolete change.
            var expired = deadline.IsExpired(_node.Clock);
            cancellationToken.ThrowIfCancellationRequested();
            token.ThrowIfCancellationRequested();
            if (expired) throw TimedOut();
            if (Revision != change.Revision) throw SharpLinkNode.Conflict();
            next.Start(change: limit);
            // Expiry setup can run application clock code before the first
            // dial. Never wait for readiness if it withdrew this candidate.
            cancellationToken.ThrowIfCancellationRequested();
            token.ThrowIfCancellationRequested();
            await next.WaitForPublicationAsync(limit.WaitToken).ConfigureAwait(false);
            // A clock can synchronously remove or replace this target. Sample
            // before ownership checks and share one instant across all sessions.
            var now = _node.Clock.GetUtcNow();
            if (deadline.IsExpired(_node.Clock)) throw TimedOut();
            var receipt = _node.PublishTarget(this, change.Revision, next, snapshot?.Revision, token, now, cancellationToken);
            next = null; // Ownership moved to this target.
            return receipt;
        }
        catch (OperationCanceledException) when (change.Lifetime.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        { throw new RpcChangeException(RpcChangeCode.Conflict, "The target revision was retired."); }
        catch (OperationCanceledException) when (limit.TimedOut && !cancellationToken.IsCancellationRequested)
        { throw TimedOut(); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        { throw new OperationCanceledException(cancellationToken); }
        finally
        {
            if (next != null) change.Tail = next.Retire(unpublished: true).WhenReleased;
        }

        static RpcChangeException TimedOut()
            => new(RpcChangeCode.DeadlineExceeded, "Target change timed out.");

        static async Task ObserveAsync(Task work)
        {
            try { await work.ConfigureAwait(false); }
            catch (Exception) { /* The observer already chose the outcome. */ }
        }
    }

    /// <summary>Closes this target to new calls and starts retiring its pool.</summary>
    public ValueTask<ChangeReceipt> RemoveAsync(long? expectedRevision = null, CancellationToken cancellationToken = default)
        => new(_node.PublishTarget(this, expectedRevision ?? Revision, null, null, cancellationToken));

    /// <summary>Attempts a revision-checked removal and returns the existing receipt for a repeated withdrawal.</summary>
    public ValueTask<ChangeResult<ChangeReceipt>> TryRemoveAsync(long? expectedRevision = null, CancellationToken cancellationToken = default)
        => ChangeResult<ChangeReceipt>.TryAsync(() => RemoveAsync(expectedRevision, cancellationToken));

    /// <inheritdoc />
    public ValueTask DisposeAsync()
        // Disposal joins this owner's removal even if its revision changed
        // while waiting for the registry lock. Explicit changes still use CAS.
        => new(_node.PublishTarget(this, null, null, null, default).Retirement.WhenReleased);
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

internal sealed partial class TargetSet(SharpLinkNode node, NodeTargetOptions options,
    Dictionary<string, ContractView[]> requirements, DateTimeOffset? expires, CancellationToken stopping, TargetPool pool)
{
    private readonly CancellationTokenSource _stop = CancellationTokenSource.CreateLinkedTokenSource(stopping);
    private readonly ConcurrentDictionary<PeerSession, BoundRoutes[]> _ready = [];
    private readonly DrainCounter _drain = new();
    private Task _workers = Task.CompletedTask;
    private int _retired;
    private readonly CancellationTokenSource _discard = new();
    private readonly List<Task> _changes = [];
    private TaskCompletionSource? _attemptsReleased;

    internal void TrackAttempt(Lock gate, object attempt, DeadlineCancellation cancellation, bool stream)
    {
        _drain.Track(gate, attempt, cancellation);
        ++_drain.Calls;
        if (stream) ++_drain.Streams;
    }

    internal void ReturnAttempt(object attempt, bool stream)
    {
        _drain.Untrack(attempt);
        if (stream) --_drain.Streams;
        if (--_drain.Calls == 0) _attemptsReleased?.TrySetResult();
    }

    // Registration and displacement are serialized by the node gate. Once
    // retired, this list is closed and can be awaited outside the gate.
    internal TargetChange TrackChange(long revision)
    {
        var change = new TargetChange(revision, _stop.Token);
        _changes.RemoveAll(task => task.IsCompletedSuccessfully);
        _changes.Add(change.Released);
        return change;
    }

    private readonly TaskCompletionSource<Exception?> _publication = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal bool Expired => ExpiredAt(node.Clock.GetUtcNow());
    private bool ExpiredAt(DateTimeOffset now) => Volatile.Read(ref _expired) != 0 || expires <= now;
    internal bool CanPublish(DateTimeOffset now) => !ExpiredAt(now) && (options.Endpoints.Count == 0 || Status(0, now).IsReady);

    // The same expiry monitor ends warm-up and supervises the published
    // snapshot. Recheck readiness and expiry under the node lock when swapping.
    internal async Task WaitForPublicationAsync(CancellationToken token)
    {
        // A cancelled writer may leave before the monitor reports an error.
        // Carry it as data so the unobserved handoff cannot fault retirement.
        var failure = await _publication.Task.WaitAsync(token).ConfigureAwait(false);
        if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
    }

    private bool Eligible(PeerSession session, DateTimeOffset? now = null)
        => session.IsActiveAt(now) && session.CanInvoke && (options.PeerId == null || session.PeerId == options.PeerId) &&
           (options.PeerId == null && options.TenantId == null || session.Authentication?.TenantId == options.TenantId) &&
           (options.RequiredScope == null || session.Authentication?.HasScope(options.RequiredScope) == true);

    private PeerSession[] Snapshot(DateTimeOffset now) =>
        Volatile.Read(ref _retired) != 0 || ExpiredAt(now) || _stop.IsCancellationRequested ? [] :
        _ready.Where(pair => Eligible(pair.Key, now) && !pair.Value.Any(route => route.Retired)).Select(pair => pair.Key).ToArray();

    internal NodeTargetStatus Status(long revision, DateTimeOffset? now = null)
    {
        var sessions = Snapshot(now ?? node.Clock.GetUtcNow());
        var endpoints = sessions.Select(s => s.EndpointName).Distinct(StringComparer.Ordinal).Count();
        return new(endpoints, sessions.Length, endpoints >= options.MinimumReadyEndpoints &&
            sessions.Length >= options.MinimumReadySessions, revision);
    }

    internal bool MeetsMinimum(IEnumerable<PeerSession> cohort, PeerSession? selected = null, DateTimeOffset? now = null)
    {
        var eligible = Snapshot(now ?? node.Clock.GetUtcNow());
        var members = cohort.Where(eligible.Contains).Distinct().ToArray();
        return members.Length > 0 && (selected == null || members.Contains(selected)) &&
            (options.AllowDegraded || members.Length >= options.MinimumReadySessions &&
            members.Select(peer => peer.EndpointName).Distinct(StringComparer.Ordinal).Count() >= options.MinimumReadyEndpoints);
    }

    internal PeerSession[] SelectSessions()
    {
        var now = node.Clock.GetUtcNow();
        var sessions = Snapshot(now);
        return MeetsMinimum(sessions, now: now) ? sessions : [];
    }

    internal Retirement Retire(bool unpublished = false)
    {
        // Failed candidates have no submitted target work to drain. Abort even
        // if a half-open peer never answers GoAway and the clock is frozen.
        if (Interlocked.Exchange(ref _retired, 1) != 0) return new([_drain], node.Clock);
        // Submission, return and publication share the node gate. Unpublished
        // candidates cannot have calls. A disconnected peer may finish before
        // an outgoing upload, so the workers alone cannot certify release.
        if (_drain.Calls != 0)
        {
            _attemptsReleased = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _changes.Add(_attemptsReleased.Task);
        }
        _capacity.Retire();
        _ = Task.Run(async () =>
        {
            _publication.TrySetCanceled();
            try
            {
                if (unpublished) _discard.Cancel();
                await Task.WhenAll(_changes.Append(_workers).Append(_stop.CancelAsync())).ConfigureAwait(false);
                _drain.Completion.TrySetResult();
            }
            catch (Exception error) { _drain.Completion.TrySetException(error); }
            finally { _drain.Clear(); _stop.Dispose(); _discard.Dispose(); }
        });
        return new([_drain], node.Clock);
    }
}
