using System.Reflection;

namespace SharpLink;

public sealed partial class SharpLinkNode
{
    private readonly Dictionary<long, RpcRegistration> _directory = [];
    private readonly Queue<ChangeReceipt> _history = [];
    private readonly HashSet<Task> _retirements = [];
    private Queue<Exception>? _retirementFailures;
    private long _omittedFailures;

    private long _generation;
    private int _preparing;
    private readonly TaskCompletionSource _prepared = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Unique revision namespace of this node.</summary>
    public Guid PublisherEpoch { get; } = Guid.NewGuid();

    /// <summary>Finds a recent local publication or returns null when unknown.</summary>
    public ChangeReceipt? GetChange(Guid operationId)
    {
        lock (_gate) return _history.FirstOrDefault(item => item.OperationId == operationId);
    }

    /// <summary>Looks up a local publication or reports Unknown when it is outside retained history.</summary>
    public ChangeResult<ChangeReceipt> TryGetChange(Guid operationId)
        => GetChange(operationId) is { } receipt ? new(receipt, null) :
            new(null, new RpcChangeException(RpcChangeCode.Unknown, "Publication is outside retained history."));

    private void CheckMutable(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_state is not (NodeState.Created or NodeState.Starting or NodeState.Running))
            throw new RpcChangeException(RpcChangeCode.InvalidState, "The node no longer accepts changes.");
    }

    private readonly struct Preparation(SharpLinkNode node) : IDisposable
    {
        public void Dispose()
        {
            lock (node._gate)
            {
                if (--node._preparing == 0 && node._state is NodeState.Draining or NodeState.Stopped or NodeState.Faulted)
                    node._prepared.TrySetResult();
            }
        }
    }

    internal Task ProducersDrained => _prepared.Task;

    internal IDisposable HoldProducer() => TryHoldProducer() ?? throw PeerSession.Unavailable();

    internal IDisposable? TryHoldProducer()
    {
        lock (_gate)
        {
            if (_state != NodeState.Running) return null;
            ++_preparing;
            return new Preparation(this);
        }
    }

    private Preparation Prepare()
    {
        lock (_gate)
        {
            CheckMutable(default);
            ++_preparing;
            return new(this);
        }
    }

    /// <summary>Publishes an explicit service registration atomically. Caller instances remain externally owned.</summary>
    public ValueTask<RpcService<T>> CreateServiceAsync<T>(T instance, Expose expose, CancellationToken cancellationToken = default)
        where T : class, IService
    {
        var owner = new RpcService<T>(this, expose);
        Change(owner, 0, () => Single(instance), cancellationToken);
        return new(owner);
    }

    /// <summary>Publishes an explicit service registration atomically. Caller instances remain externally owned.</summary>
    public ValueTask<RpcService<T>> CreateServiceAsync<T>(Func<IServiceProvider, T> factory, RpcLifetime lifetime,
        Expose expose, CancellationToken cancellationToken = default) where T : class, IService
    {
        var owner = new RpcService<T>(this, expose);
        Change(owner, 0, () => Single(factory, lifetime), cancellationToken);
        return new(owner);
    }

    /// <summary>Publishes an explicit service registration atomically. Caller instances remain externally owned.</summary>
    public ValueTask<RpcServiceGroup> CreateServiceAsync(Assembly assembly, Expose expose, CancellationToken cancellationToken = default)
    {
        var owner = new RpcServiceGroup(this, expose);
        Change(owner, 0, () => Group(assembly), cancellationToken);
        return new(owner);
    }

    /// <summary>Publishes services or returns the conflict without replacing an existing registration.</summary>
    public ValueTask<ChangeResult<RpcService<T>>> TryCreateServiceAsync<T>(T instance, Expose expose, CancellationToken cancellationToken = default)
        where T : class, IService
        => ChangeResult<RpcService<T>>.TryAsync(() => CreateServiceAsync(instance, expose, cancellationToken));

    /// <summary>Publishes services or returns the conflict without replacing an existing registration.</summary>
    public ValueTask<ChangeResult<RpcService<T>>> TryCreateServiceAsync<T>(Func<IServiceProvider, T> factory, RpcLifetime lifetime,
        Expose expose, CancellationToken cancellationToken = default) where T : class, IService
        => ChangeResult<RpcService<T>>.TryAsync(() => CreateServiceAsync(factory, lifetime, expose, cancellationToken));

    /// <summary>Publishes services or returns the conflict without replacing an existing registration.</summary>
    public ValueTask<ChangeResult<RpcServiceGroup>> TryCreateServiceAsync(Assembly assembly, Expose expose, CancellationToken cancellationToken = default)
        => ChangeResult<RpcServiceGroup>.TryAsync(() => CreateServiceAsync(assembly, expose, cancellationToken));

    internal Dictionary<long, ServiceGeneration> Single<T>(T instance, RpcService<T>? owner = null)
        where T : class, IService
    {
        ArgumentNullException.ThrowIfNull(instance);
        return Single<T>(_ => instance, RpcLifetime.Singleton, owner, owned: false);
    }

    internal Dictionary<long, ServiceGeneration> Single<T>(Func<IServiceProvider, T> factory, RpcLifetime lifetime,
        RpcService<T>? owner = null, bool owned = true) where T : class, IService
    {
        ArgumentNullException.ThrowIfNull(factory);
        ServiceGeneration.ValidateLifetime(lifetime);
        bool imported;
        ModuleAssets assets;
        if (owner == null) assets = LoadAssets(typeof(T).Assembly, out imported, requireStatic: true);
        else
        {
            // Only this registration may borrow its current graph. A released
            // explicit import must grant neither a new service nor a new proxy.
            lock (_gate)
            {
                if (owner.Removed != null) throw Conflict();
                var prior = owner.Primary.Values.Single();
                assets = prior.Assets.Retain();
                imported = prior.ReusedImport;
            }
        }
        try
        {
            var generation = new ServiceGeneration(Interlocked.Increment(ref _generation), _services,
                assets, typeof(T), factory, lifetime, owned, imported, trackResolution: owned && _services is not NoServices);
            return new() { [generation.Contract.ContractId] = generation };
        }
        finally { assets.Release(); }
    }

    internal Dictionary<long, ServiceGeneration> Override<T>(RpcServiceGroup owner, T instance) where T : class, IService
    {
        ArgumentNullException.ThrowIfNull(instance);
        ModuleAssets assets;
        lock (_gate)
        {
            if (owner.Removed != null) throw Conflict();
            var prior = owner.Primary.Values.SingleOrDefault(item => item.Contract.ContractType == typeof(T))
                ?? throw new RpcChangeException(RpcChangeCode.NotFound, "This group does not own that exact contract.");
            assets = prior.Assets.Retain();
        }
        // The group itself owns the implicit contract and codec leases. Preserve the
        // exact graph, including its load context, through a local instance override.
        using (assets)
        {
            var generation = new ServiceGeneration(Interlocked.Increment(ref _generation), _services,
                assets, typeof(T), _ => instance, RpcLifetime.Singleton, false);
            return new() { [generation.Contract.ContractId] = generation };
        }
    }

    internal Dictionary<long, ServiceGeneration> Group(Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        if (!System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported)
            throw new RpcChangeException(RpcChangeCode.PlatformNotSupported, "Register static service instances instead.");
        var assets = LoadAssets(assembly, out var imported);
        var items = new Dictionary<long, ServiceGeneration>();
        try
        {
            var generated = assets.Items[assembly].Manifest.Services;
            // Validate the entire group before preparing any generation. Never
            // resolve a scoped or transient dependency just to test availability.
            if (generated.Any(service => service.Dependencies.Count != 0))
            {
                var available = _services as IServiceProviderIsService ?? _services.GetService<IServiceProviderIsService>();
                foreach (var service in generated)
                    foreach (var dependency in service.Dependencies)
                        if (_services is NoServices || available?.IsService(dependency) == false)
                            throw new RpcChangeException(RpcChangeCode.InvalidManifest,
                                $"Required dependency '{dependency.FullName}' for '{service.ImplementationName}' is not registered.");
            }
            foreach (var service in generated)
            {
                if (!service.ContractType.IsAssignableFrom(service.ImplementationType) || items.ContainsKey(service.ContractId))
                    throw new RpcChangeException(RpcChangeCode.InvalidManifest, "Duplicate or incompatible implementation.");
                var item = new ServiceGeneration(Interlocked.Increment(ref _generation), _services, assets,
                    service.ContractType, service.Activator, (RpcLifetime)service.Lifetime, true, imported);
                items.Add(service.ContractId, item);
                if (item.Contract.ContractId != service.ContractId)
                    throw new RpcChangeException(RpcChangeCode.InvalidManifest, "Incorrect service contract.");
            }
            if (items.Count == 0) throw new RpcChangeException(RpcChangeCode.NoServices, "The assembly declares no services.");
            return items;
        }
        catch { lock (_gate) Retire(items.Values); throw; }
        finally { assets.Release(); }
    }

    internal static RpcChangeException Conflict() => new(RpcChangeCode.Conflict, "Registration revision or owner changed.");

    internal ChangeReceipt Change(RpcRegistration owner, long expected, Func<Dictionary<long, ServiceGeneration>> build,
        CancellationToken token, bool partial = false, RpcRollout? stage = null)
    {
        token.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(owner.Exposure);
        if (!owner.Exposure.Endpoints.All(name => _endpoints.TryGetValue(name, out var endpoint) && !endpoint.OutboundOnly))
            throw new ArgumentException("Exposure contains unknown or outbound-only endpoints.");
        using var preparation = Prepare();
        var candidate = build();
        var published = false;
        try
        {
            // Primary maps and method facts are immutable after publication. Run
            // generated schema accessors outside the node gate, then recheck the
            // revision before publishing any of the candidate's verified views.
            bool compatible = true;
            if (stage != null)
            {
                Dictionary<long, ServiceGeneration> snapshot;
                lock (_gate) snapshot = Current();
                compatible = candidate.Count == snapshot.Count && snapshot.All(pair =>
                    candidate.TryGetValue(pair.Key, out var replacement) && replacement.Preserves(pair.Value));
            }
            lock (_gate)
            {
                var current = Current();
                foreach (var (id, item) in candidate)
                {
                    if (_directory.TryGetValue(id, out var existing) && existing != owner)
                        throw new RpcChangeException(RpcChangeCode.AlreadyExists, "The contract already has an owner.");
                    if (partial && (!current.TryGetValue(id, out var old) || old.Contract.ContractType != item.Contract.ContractType))
                        throw new RpcChangeException(RpcChangeCode.NotFound, "This group does not own that exact contract.");
                }
                // Check duplicate owners before graph conflicts: a concurrent
                // create may have published the same service and its module.
                if (!partial && candidate.Count > 0)
                {
                    var graph = candidate.Values.First();
                    // Current() established that a typed update still owns this
                    // immutable graph. New publications must validate their imports.
                    if (owner is RpcServiceGroup || !current.TryGetValue(graph.Contract.ContractId, out var prior) ||
                        !ReferenceEquals(prior.Assets, graph.Assets))
                        ValidateImports(graph.Assets, graph.ReusedImport, includeServices: owner is RpcServiceGroup);
                }
                if (!partial && owner.Exposure.MethodScopes.Keys.Any(method =>
                    !candidate.Values.Any(item => item.Contract.Methods.Any(m => m.Name == method))))
                    throw new ArgumentException("Exposure refers to an unknown method.");
                if (stage != null)
                {
                    if (!compatible)
                        throw new RpcChangeException(RpcChangeCode.Incompatible, "A staged generation must support all current methods.");
                    owner.Staged = candidate;
                    owner.Rollout = stage;
                    owner.Weight = 0;
                    published = true;
                    return Commit(owner, [], candidate.Keys);
                }
                var next = partial ? new Dictionary<long, ServiceGeneration>(current) : candidate;
                if (partial) foreach (var (id, service) in candidate) next[id] = service;
                var oldItems = current.Values.Where(x => !partial || candidate.ContainsKey(x.Contract.ContractId)).ToArray();
                foreach (var old in oldItems) _directory.Remove(old.Contract.ContractId);
                foreach (var id in candidate.Keys) _directory[id] = owner;
                owner.Primary = next;
                published = true;
                return Commit(owner, oldItems, candidate.Keys.Concat(oldItems.Select(x => x.Contract.ContractId)));
            }
        }
        finally { if (!published) lock (_gate) Retire(candidate.Values); }

        Dictionary<long, ServiceGeneration> Current()
        {
            CheckMutable(token);
            if (owner.Version != expected || owner.Removed != null) throw Conflict();
            if (owner.Staged != null)
                throw new RpcChangeException(RpcChangeCode.RolloutInProgress, "Finish the current rollout first.");
            return owner.Primary;
        }
    }

    internal RpcGenerationId GetGeneration(RpcRegistration owner, RpcRollout? rollout, long contract)
    {
        lock (_gate)
        {
            if (owner.Removed != null || rollout != null && owner.Rollout != rollout) throw Conflict();
            var services = rollout == null ? owner.Primary : owner.Staged!;
            if (!services.TryGetValue(contract, out var service))
                throw new RpcChangeException(RpcChangeCode.NotFound, "This registration does not own the contract.");
            return new(PublisherEpoch, owner.RegistrationId, service.Generation);
        }
    }

    internal RpcRollout Stage(RpcRegistration owner, long expected, Func<Dictionary<long, ServiceGeneration>> build, CancellationToken token)
    {
        var rollout = new RpcRollout(owner);
        Change(owner, expected, build, token, stage: rollout);
        return rollout;
    }

    internal ChangeReceipt UpdateRollout(RpcRollout rollout, long expected, int? weight, bool promote,
        CancellationToken token, CancellationToken caller = default)
    {
        lock (_gate)
        {
            // Keep an already selected coordination deadline. Otherwise check
            // the original caller or disconnect even if its callback is queued.
            CheckMutable(token);
            caller.ThrowIfCancellationRequested();
            var owner = rollout.Owner;
            if (owner.Rollout != rollout || expected != owner.Version || owner.Staged == null) throw Conflict();
            if (weight.HasValue)
            {
                owner.Weight = weight.Value;
                return Commit(owner, [], owner.Primary.Keys);
            }
            var retire = promote ? owner.Primary : owner.Staged;
            if (promote) owner.Primary = owner.Staged;
            owner.Staged = null;
            owner.Rollout = null;
            return Commit(owner, retire.Values, owner.Primary.Keys);
        }
    }

    internal ChangeReceipt Remove(RpcRegistration owner, long? expected, CancellationToken token)
    {
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            if (expected != null && expected != owner.Version) throw Conflict();
            if (owner.Removed != null) return owner.Removed;
            var keys = owner.Primary.Keys.ToArray();
            var retired = AllGenerations(owner).ToArray();
            // Explicit withdrawal ends the registration's recovery scope.
            // A future registration cannot resume an earlier operation.
            if (_recoveries.Count != 0) _recoveries.RemoveAll(item => item.Local.Registration == owner.RegistrationId);
            foreach (var id in keys) _directory.Remove(id);
            owner.Primary = [];
            owner.Staged = null;
            owner.Rollout = null;
            return Commit(owner, retired, keys, withdrawing: true);
        }
    }

    private static IEnumerable<ServiceGeneration> AllGenerations(RpcRegistration owner)
        => owner.Staged == null ? owner.Primary.Values : owner.Primary.Values.Concat(owner.Staged.Values);

    internal sealed class RetirementFailureSummary(long count) : Exception($"{count} earlier retirement failures omitted.")
    {
        internal long Count { get; } = count;
    }

    // The public receipt keeps its original task. Bound the node's separate
    // shutdown history by failures, including multiple errors in one group.
    private bool CollectRetirement(Task task)
    {
        if (!task.IsFaulted) return task.IsCompletedSuccessfully;
        _retiringCalls.RemoveAll(static counter => counter.Calls == 0);
        var failures = _retirementFailures ??= new();
        foreach (var error in task.Exception!.InnerExceptions)
        {
            if (failures.Count == 256)
            {
                failures.Dequeue();
                ++_omittedFailures;
            }
            failures.Enqueue(error);
        }
        return true;
    }

    // Order failures by observation under the node gate. Registration also
    // sweeps completed tasks whose callbacks have not yet acquired the gate.
    private void TrackRetirement(Task task)
    {
        if (_state is NodeState.Draining or NodeState.Stopped or NodeState.Faulted)
        {
            if (!task.IsCompletedSuccessfully) _retirements.Add(task);
            return;
        }
        _retirements.RemoveWhere(CollectRetirement);
        if (CollectRetirement(task) || !_retirements.Add(task)) return;
        using var flow = ExecutionContext.IsFlowSuppressed() ? default : ExecutionContext.SuppressFlow();
        _ = task.ContinueWith(static (completed, state) =>
        {
            var node = (SharpLinkNode)state!;
            lock (node._gate)
                if (node._state is (NodeState.Created or NodeState.Starting or NodeState.Running) &&
                    node._retirements.Remove(completed))
                    node.CollectRetirement(completed);
        }, this, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted |
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private void SealRetirements()
    {
        _retirements.RemoveWhere(CollectRetirement);
        if (_retirementFailures == null) return;
        if (_omittedFailures != 0)
            _retirementFailures.Enqueue(new RetirementFailureSummary(_omittedFailures));
        var history = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        history.SetException(_retirementFailures);
        _retirements.Add(history.Task);
        _retirementFailures = null;
    }

    private Retirement Retire(IEnumerable<ServiceGeneration> retired)
    {
        var items = retired.ToArray();
        var retirement = new Retirement(items.Select(x => x.Drain), Clock);
        if (items.Length == 0) return retirement;
        TrackRetirement(retirement.WhenReleased);
        NodeTelemetry.ObserveRetirement(retirement.WhenReleased);
        _retiringCalls.RemoveAll(counter => counter.Calls == 0);
        foreach (var service in items)
        {
            if (service.Drain.Calls != 0) _retiringCalls.Add(service.Drain);
            service.Retire();
        }
        return retirement;
    }

    private ChangeReceipt Commit(RpcRegistration owner, IEnumerable<ServiceGeneration> retired, IEnumerable<long> affected,
        bool withdrawing = false)
    {
        ++_catalogRevision;
        var keys = affected.Distinct().ToArray();
        var receipt = new ChangeReceipt(Guid.NewGuid(), PublisherEpoch, owner.RegistrationId,
            ++owner.Version, Retire(retired), Array.AsReadOnly(keys));
        if (owner.Rollout != null) owner.Rollout.Version = receipt.Revision;
        owner.LastChange = receipt;
        if (withdrawing) owner.Removed = receipt;
        SignalCapacity();
        if (_history.Count == 256) _history.Dequeue();
        _history.Enqueue(receipt);
        if (_state == NodeState.Running)
            foreach (var peer in _sessions.Values)
                peer.Invalidate(keys, peer.WatchingCatalog && InScope(owner, peer.EndpointName, peer.Authentication));
        return receipt;
    }
}
