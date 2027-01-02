namespace SharpLink;

/// <summary>Lifecycle of a node.</summary>
public enum NodeState
{
    /// <summary>Built with no bound listeners.</summary>
    Created,
    /// <summary>Preparing required resources.</summary>
    Starting,
    /// <summary>Accepting calls.</summary>
    Running,
    /// <summary>Closed to new work.</summary>
    Draining,
    /// <summary>Graceful stop has ended.</summary>
    Stopped,
    /// <summary>Startup or supervision failed.</summary>
    Faulted,
}
/// <summary>Ownership boundary for activated services.</summary>
public enum RpcLifetime
{
    /// <summary>One instance for the generation.</summary>
    Singleton,
    /// <summary>One instance for each session and generation.</summary>
    Session,
    /// <summary>One instance per physical invocation.</summary>
    Call,
}
/// <summary>Stable reason for rejection of a change.</summary>
public enum RpcChangeCode
{
    /// <summary>Operation outside retained history.</summary>
    Unknown,
    /// <summary>Another registration owns a contract.</summary>
    AlreadyExists,
    /// <summary>Owner or revision changed.</summary>
    Conflict,
    /// <summary>No service declared in the manifest.</summary>
    NoServices,
    /// <summary>Required definition absent.</summary>
    NotFound,
    /// <summary>The node no longer accepts changes.</summary>
    InvalidState,
    /// <summary>An invalid generated artifact or dependency.</summary>
    InvalidManifest,
    /// <summary>The asset has outstanding holders.</summary>
    InUse,
    /// <summary>Incompatible method view.</summary>
    Incompatible,
    /// <summary>A staged generation still exists.</summary>
    RolloutInProgress,
    /// <summary>Dynamic registration unavailable.</summary>
    PlatformNotSupported,
    /// <summary>The target cannot reserve the capacity required to warm a replacement pool.</summary>
    Unavailable,
    /// <summary>The target change exceeded its resolution and preparation deadline.</summary>
    DeadlineExceeded,
}

/// <summary>An expected control plane rejection.</summary>
public sealed class RpcChangeException(RpcChangeCode code, string message) : InvalidOperationException(message)
{
    /// <summary>Gets the stable reason for a rejected operation.</summary>
    public RpcChangeCode Code { get; } = code;
}

/// <summary>Outcome of an attempted mutation including any expected rejection.</summary>
public readonly record struct ChangeResult<T>(T? Value, RpcChangeException? Error)
{
    /// <summary>Whether the change was committed.</summary>
    public bool Succeeded => Error is null && Value is not null;
    /// <summary>Gets the stable reason for a rejected operation.</summary>
    public RpcChangeCode? Code => Error?.Code;

    internal static async ValueTask<ChangeResult<T>> TryAsync(Func<ValueTask<T>> change)
    {
        try { return new(await change().ConfigureAwait(false), null); }
        catch (RpcChangeException error) { return new(default, error); }
    }
}

/// <summary>One revision of a particular registration or policy on a particular node.
/// Keep all three fields when saving or forwarding a change condition. A revision number
/// alone carries no information about its publisher or owner.</summary>
public readonly record struct RpcChangeRevision(Guid PublisherEpoch, Guid RegistrationId, long Revision)
{
    // Epoch and owner are immutable on the receiver. Forward the original
    // number so the existing commit check also detects races during preparation.
    internal bool Matches(RpcChangeRevision current, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return this == current;
    }

    internal long Require(RpcChangeRevision current, CancellationToken token)
        => Matches(current, token) ? Revision : throw SharpLinkNode.Conflict();
}

/// <summary>Identifies one local publication and the retirement of its displaced generations.</summary>
public sealed record ChangeReceipt(Guid OperationId, Guid PublisherEpoch, Guid RegistrationId,
    long Revision, Retirement Retirement, IReadOnlyList<long> AffectedContracts)
{
    /// <summary>The published revision, independent of later changes to the owner.</summary>
    public RpcChangeRevision RevisionStamp => new(PublisherEpoch, RegistrationId, Revision);
}

internal sealed class DrainCounter(Lock? initialGate = null)
{
    internal int Calls;
    internal int Streams;
    internal readonly TaskCompletionSource Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // Admission and return already hold the node gate. Keep one inline slot
    // for serial calls and reuse a table only when calls overlap. The lease
    // itself stays the same size and no extra cancellation source is needed.
    private Lock? _gate = initialGate;
    private bool _cancelled;
    private object? _first;
    private DeadlineCancellation? _source;
    private Dictionary<object, DeadlineCancellation>? _others;

    internal void Track(Lock gate, object lease, DeadlineCancellation? source)
    {
        if (source == null) return;
        _gate = gate;
        if (_first == null) (_first, _source) = (lease, source);
        else (_others ??= new(ReferenceEqualityComparer.Instance)).Add(lease, source);
    }

    internal void Untrack(object lease)
    {
        if (ReferenceEquals(_first, lease)) (_first, _source) = (null, null);
        else _others?.Remove(lease);
    }

    // An outbound call captures the pipeline before constructing its
    // deadline. A grace expiry can win even before the first source exists.
    internal void TrackBudget(DeadlineCancellation source)
    {
        lock (_gate!)
        {
            if (!_cancelled)
            {
                Track(_gate!, source, source);
                return;
            }
        }
        source.Stop();
    }

    internal void UntrackBudget(DeadlineCancellation source)
    {
        lock (_gate!) Untrack(source);
    }

    // No new admissions can occur after retirement. Detach under the same
    // gate as return, then signal outside it so callbacks can reenter the node.
    internal void RequestCancellation()
    {
        if (_gate is not { } gate) return;
        DeadlineCancellation? first;
        Dictionary<object, DeadlineCancellation>? others;
        lock (gate)
        {
            _cancelled = true;
            first = _source;
            others = _others;
            _first = null;
            _source = null;
            _others = null;
        }
        first?.Stop();
        if (others != null)
            foreach (var source in others.Values) source.Stop();
    }

    internal void Clear()
    {
        if (_gate is not { } gate) return;
        lock (gate)
        {
            _first = null;
            _source = null;
            _others = null;
            _gate = null;
        }
    }
}

/// <summary>Tracks physical release independently from the publication transaction.</summary>
public sealed class Retirement
{
    private readonly DrainCounter[] _counters;
    private readonly TimeProvider _clock;
    private int _overdue;

    internal Retirement(IEnumerable<DrainCounter> counters, TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
        _counters = counters.ToArray();
        WhenReleased = Task.WhenAll(_counters.Select(counter => counter.Completion.Task));
    }

    /// <summary>Completes after all displaced calls, streams and owned services have been released.</summary>
    public Task WhenReleased { get; }
    /// <summary>Number of active leases, including streams.</summary>
    public int RemainingCalls => _counters.Sum(item => Volatile.Read(ref item.Calls));
    /// <summary>Number of active streaming leases.</summary>
    public int RemainingStreams => _counters.Sum(item => Volatile.Read(ref item.Streams));
    /// <summary>Whether physical cleanup finished successfully.</summary>
    public bool ReferencesReleased => WhenReleased.IsCompletedSuccessfully;
    /// <summary>Waits for physical cleanup. Cancellation affects only this observer.</summary>
    public Task WaitAsync(CancellationToken cancellationToken = default) => WhenReleased.WaitAsync(cancellationToken);

    /// <summary>Waits for physical release during the grace period. At expiry, requests cooperative
    /// cancellation of remaining calls and returns false. A canceled observer never requests
    /// cancellation. Uncooperative calls retain their leases until <see cref="WhenReleased"/> completes.</summary>
    public async Task<bool> DrainAsync(TimeSpan gracePeriod, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(gracePeriod, TimeSpan.Zero);
        cancellationToken.ThrowIfCancellationRequested();
        // A custom clock can throw while creating the observer's timer.
        // Registration failure does not mean that the grace period elapsed.
        var observation = WhenReleased.WaitAsync(gracePeriod, _clock, cancellationToken);
        try
        {
            await observation.ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException)
        {
            if (WhenReleased.IsCompleted)
            {
                // Preserve a TimeoutException thrown by user disposal itself.
                await WhenReleased.ConfigureAwait(false);
                return true;
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (Interlocked.Exchange(ref _overdue, 1) == 0)
            {
                foreach (var counter in _counters) counter.RequestCancellation();
                NodeTelemetry.RetirementOverdue();
            }
            return false;
        }
    }
}

/// <summary>Explicit local endpoint and identity constraints on a publication.</summary>
public sealed class Expose
{
    internal FrozenSet<string> Endpoints { get; }
    internal string? Scope { get; }

    internal FrozenDictionary<string, string> MethodScopes { get; }
    internal string? GenerationScope { get; }
    internal string? HealthProbeScope { get; }

    private Expose(IEnumerable<string> endpoints, string? scope, FrozenDictionary<string, string>? methods = null,
        string? generationScope = null, string? healthProbeScope = null)
        => (Endpoints, Scope, MethodScopes, GenerationScope, HealthProbeScope) = (endpoints.ToFrozenSet(StringComparer.Ordinal), scope,
            methods ?? FrozenDictionary<string, string>.Empty, generationScope, healthProbeScope);

    /// <summary>Allows callers with this additional scope to select an exact generation or a stable cohort.
    /// Contract and method permissions remain required. By default only publisher-selected bindings are allowed.</summary>
    public Expose AllowGenerationSelection(string requiredScope)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(requiredScope);
        return new(Endpoints, Scope, MethodScopes, requiredScope, HealthProbeScope);
    }

    /// <summary>Allows authenticated callers with this additional scope to issue business health probes.
    /// Probes still require method access and admission, but never contribute to rollout health.</summary>
    public Expose AllowHealthProbes(string requiredScope)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(requiredScope);
        return new(Endpoints, Scope, MethodScopes, GenerationScope, requiredScope);
    }

    /// <summary>Requires an additional scope on all overloads of the named method.</summary>
    public Expose RequireMethodScope(string method, string scope)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(method);
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);
        var methods = new Dictionary<string, string>(MethodScopes, StringComparer.Ordinal);
        methods.Add(method, scope);
        return new(Endpoints, Scope, methods.ToFrozenDictionary(StringComparer.Ordinal), GenerationScope, HealthProbeScope);
    }

    internal bool Permits(string method, SharpLinkAuthenticationContext? auth) =>
        !MethodScopes.TryGetValue(method, out var scope) || auth?.HasScope(scope) == true;

    /// <summary>Restricts publication to the named local endpoints.</summary>
    public static Expose On(params string[] endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        if (endpoints.Length == 0 || endpoints.Any(string.IsNullOrWhiteSpace))
            throw new ArgumentException("Supply a nonempty list of endpoint names.", nameof(endpoints));
        return new(endpoints, null);
    }

    /// <summary>Requires an exact scope in addition to the local endpoint.</summary>
    public Expose RequireScope(string scope)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);
        return new(Endpoints, scope, MethodScopes, GenerationScope, HealthProbeScope);
    }
}
