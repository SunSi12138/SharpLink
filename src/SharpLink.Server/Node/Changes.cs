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

/// <summary>Identifies one local publication and the retirement of its displaced generations.</summary>
public sealed record ChangeReceipt(Guid OperationId, Guid PublisherEpoch, Guid RegistrationId,
    long Revision, Retirement Retirement, IReadOnlyList<long> AffectedContracts);

internal sealed class DrainCounter
{
    internal int Calls;
    internal int Streams;
    internal readonly TaskCompletionSource Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

/// <summary>Tracks physical release independently from the publication transaction.</summary>
public sealed class Retirement
{
    private readonly DrainCounter[] _counters;
    internal Retirement(IEnumerable<DrainCounter> counters)
    {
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
}

/// <summary>Explicit local endpoint and identity constraints on a publication.</summary>
public sealed class Expose
{
    internal FrozenSet<string> Endpoints { get; }
    internal string? Scope { get; }

    internal FrozenDictionary<string, string> MethodScopes { get; }
    internal string? GenerationScope { get; }

    private Expose(IEnumerable<string> endpoints, string? scope, FrozenDictionary<string, string>? methods = null,
        string? generationScope = null)
        => (Endpoints, Scope, MethodScopes, GenerationScope) = (endpoints.ToFrozenSet(StringComparer.Ordinal), scope,
            methods ?? FrozenDictionary<string, string>.Empty, generationScope);

    /// <summary>Allows callers with this additional scope to select an exact generation or a stable cohort.
    /// Contract and method permissions remain required. By default only publisher-selected bindings are allowed.</summary>
    public Expose AllowGenerationSelection(string requiredScope)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(requiredScope);
        return new(Endpoints, Scope, MethodScopes, requiredScope);
    }

    /// <summary>Requires an additional scope on all overloads of the named method.</summary>
    public Expose RequireMethodScope(string method, string scope)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(method);
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);
        var methods = new Dictionary<string, string>(MethodScopes, StringComparer.Ordinal);
        methods.Add(method, scope);
        return new(Endpoints, Scope, methods.ToFrozenDictionary(StringComparer.Ordinal), GenerationScope);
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
        return new(Endpoints, scope, MethodScopes, GenerationScope);
    }
}
