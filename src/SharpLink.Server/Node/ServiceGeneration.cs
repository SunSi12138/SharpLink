namespace SharpLink;

internal sealed class ActivatedService(object instance, bool owned, IServiceScope? scope) : IAsyncDisposable
{
    internal object Instance { get; } = instance;
    // Calls on a shared activation may borrow the same immutable, non-owning
    // view. Only the cached owner can dispose the instance or its scope.
    private readonly ActivatedService? _borrowed = owned || scope != null ? new(instance, false, null) : null;
    internal ActivatedService Borrowed => _borrowed ?? this;
    internal bool NeedsRelease => _borrowed != null;

    /// <summary>Releases this owner and waits for outstanding cleanup.</summary>
    public async ValueTask DisposeAsync()
    {
        try
        {
            if (owned)
            {
                if (Instance is IAsyncDisposable asyncDisposable) await asyncDisposable.DisposeAsync().ConfigureAwait(false);
                else if (Instance is IDisposable disposable) disposable.Dispose();
            }
        }
        finally
        {
            if (scope is IAsyncDisposable asyncScope) await asyncScope.DisposeAsync().ConfigureAwait(false);
            else scope?.Dispose();
        }
    }
}

// Resolve immutable method facts once per generation. Admission still checks
// the current caller's scopes on every attempt, including each queue wakeup.
internal sealed class ServiceMethod(string name, RpcGeneratedPreparedMethod prepared)
{
    internal readonly string Name = name;
    internal readonly RpcGeneratedPreparedMethod Prepared = prepared;
    internal RpcMethodDescriptor Descriptor => Prepared.Descriptor;
}

internal sealed partial class ServiceGeneration
{
    private readonly IServiceProvider _services;
    private readonly Func<IServiceProvider, object> _factory;
    private readonly bool _owned;
    private readonly bool _trackResolution;
    private readonly RpcLifetime _lifetime;
    internal readonly ModuleAssets Assets;
    internal readonly bool ReusedImport;
    private readonly ConcurrentDictionary<string, Lazy<Task<ActivatedService>>> _instances = [];
    private readonly TaskCompletionSource _unused = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _leases = 1; // publication reference, dropped once at retirement
    internal readonly long Generation;
    internal readonly SharpLinkGeneratedContractDescriptor Contract;
    internal readonly ISharpLinkGeneratedAssemblyManifest Manifest;
    internal readonly FrozenDictionary<long, ServiceMethod> Methods;
    internal bool Portable => Manifest is ISharpLinkGeneratedSchemaManifest schema && schema.IsPortableContract(Contract.ContractType);
    internal readonly DrainCounter Drain = new();
    // Only publish a successful singleton activation. The original Lazy still
    // serializes creation and owns cleanup until the last generation lease.
    private ActivatedService? _singleton;
    internal ActivatedService? Singleton => Volatile.Read(ref _singleton);

    internal static void ValidateLifetime(RpcLifetime lifetime)
    {
        if (!Enum.IsDefined(lifetime)) throw new ArgumentOutOfRangeException(nameof(lifetime));
    }

    internal ServiceGeneration(long generation, IServiceProvider services, ModuleAssets assets, Type type,
        Func<IServiceProvider, object> factory, RpcLifetime lifetime, bool owned, bool reusedImport = false,
        bool trackResolution = false)
    {
        ValidateLifetime(lifetime);
        if (!assets.Items.TryGetValue(type.Assembly, out var contractOwner))
            throw new RpcChangeException(RpcChangeCode.InvalidManifest, $"Missing contract assembly for '{type}'.");
        Manifest = contractOwner.Manifest;
        var contract = Manifest.Contracts.SingleOrDefault(x => x.ContractType == type)
            ?? throw new RpcChangeException(RpcChangeCode.NotFound, $"No generated descriptor for '{type}'.");
        // A generated manifest is also an extension point. Freeze the same
        // method inventory we use to prepare the stub, before publication.
        // Later admission, change and offer paths may enumerate it under a gate.
        Contract = contract with { Methods = Array.AsReadOnly(contract.Methods.ToArray()) };
        var stub = Contract.StubFactory(contractOwner.Provider);
        Methods = Contract.Methods.ToFrozenDictionary(x => x.MethodId, x =>
            stub.TryPrepareMethod(x.MethodId, out var method) && method.Descriptor == x.Invocation
                ? new ServiceMethod(x.Name, method)
                : throw new RpcChangeException(RpcChangeCode.InvalidManifest, "Stub and manifest disagree."));
        (_services, _factory, _lifetime, _owned, Generation) = (services, factory, lifetime, owned, generation);
        _trackResolution = trackResolution;
        ReusedImport = reusedImport;
        Assets = assets.Retain(ModuleHolder.Service);
    }

    internal void Acquire(bool stream)
    {
        Interlocked.Increment(ref _leases);
        // Only admission and return write these counts, both under the node
        // gate. Retirement observers read them without that gate. Session
        // cleanup can release a lifetime reference independently.
        Volatile.Write(ref Drain.Calls, Drain.Calls + 1);
        if (stream) Volatile.Write(ref Drain.Streams, Drain.Streams + 1);
    }

    internal void Release(bool stream)
    {
        if (stream) Volatile.Write(ref Drain.Streams, Drain.Streams - 1);
        Volatile.Write(ref Drain.Calls, Drain.Calls - 1);
        DropReference();
    }

    private void DropReference()
    {
        if (Interlocked.Decrement(ref _leases) == 0) _unused.TrySetResult();
    }

    internal async ValueTask<ActivatedService> ActivateAsync(string sessionId)
    {
        if (_lifetime == RpcLifetime.Call) return await CreateAsync().ConfigureAwait(false);
        var key = _lifetime == RpcLifetime.Singleton ? string.Empty : sessionId;
        var cached = _instances.GetOrAdd(key, static (_, generation) => new(generation.CreateAsync), this);
        try
        {
            var owner = await cached.Value.ConfigureAwait(false);
            if (_lifetime == RpcLifetime.Singleton) Volatile.Write(ref _singleton, owner.Borrowed);
            return owner.Borrowed;
        }
        catch { _instances.TryRemove(new(key, cached)); throw; }
    }

    // A factory can return one disposable from several nodes, scopes or
    // generations. Claim it by identity only once, even after it is disposed.
    // A weak key keeps neither a retired object nor its module alive.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, object> OwnedInstances = new();
    private static readonly object OwnershipClaim = new();

    private async Task<ActivatedService> CreateAsync()
    {
        var scope = _lifetime != RpcLifetime.Singleton ? _services.GetService<IServiceScopeFactory>()?.CreateScope() : null;
        try
        {
            var provider = scope?.ServiceProvider ?? _services;
            FactoryProvider? tracker = !_trackResolution ? null : provider is IKeyedServiceProvider keyed
                ? new KeyedFactoryProvider(keyed) : new FactoryProvider(provider);
            object? instance = null;
            bool resolved;
            try { instance = _factory(tracker ?? provider); }
            finally { resolved = tracker?.Finish(instance) == true; }
            if (instance == null || !Contract.ContractType.IsInstanceOfType(instance))
                throw new InvalidOperationException("Factory returned a null or incompatible instance.");
            var owned = _owned && !resolved;
            if (owned && instance is IDisposable or IAsyncDisposable && !OwnedInstances.TryAdd(instance, OwnershipClaim))
                throw new InvalidOperationException("A disposable factory result already has a framework owner.");
            return new(instance, owned, scope);
        }
        catch
        {
            if (scope is IAsyncDisposable asyncScope) await asyncScope.DisposeAsync().ConfigureAwait(false);
            else scope?.Dispose();
            throw;
        }
    }

    // A user factory may return an object it obtained directly from DI. A second
    // lookup could instantiate a different transient. Observe this invocation only,
    // including keyed services, and forget all resolutions even if the factory throws.
    private class FactoryProvider(IServiceProvider provider, FactoryProvider? owner = null) : IServiceProvider, ISupportRequiredService
    {
        private readonly Lock _gate = new();
        private HashSet<object>? _resolved;
        private bool _finished;

        protected object? Record(Type serviceType, object? value)
        {
            // Resolving IServiceProvider from a scope returns the scope
            // itself. At the root it may return a different provider object.
            // Keep either path inside this one factory's ownership tracking.
            if ((serviceType == typeof(IServiceProvider) || serviceType == typeof(IKeyedServiceProvider))
                && value is IServiceProvider nested)
            {
                if (ReferenceEquals(provider, nested)) return this;
                return nested is IKeyedServiceProvider keyed
                    ? new KeyedFactoryProvider(keyed, owner ?? this) : new FactoryProvider(nested, owner ?? this);
            }
            Remember(value);
            // Microsoft DI materializes GetServices and GetKeyedServices as
            // arrays. Remember the actual elements without another resolution,
            // changing the collection type or replaying a lazy enumeration.
            if (value is IReadOnlyList<object> items && serviceType.IsConstructedGenericType &&
                serviceType.GetGenericTypeDefinition() == typeof(IEnumerable<>))
            {
                for (var i = 0; i < items.Count; i++) Remember(items[i]);
            }
            return value;
        }

        private void Remember(object? value)
        {
            if (value is IService and (IDisposable or IAsyncDisposable))
            {
                var tracker = owner ?? this;
                lock (tracker._gate)
                    if (!tracker._finished) (tracker._resolved ??= new(ReferenceEqualityComparer.Instance)).Add(value);
            }
        }

        internal bool Finish(object? instance)
        {
            lock (_gate)
            {
                _finished = true;
                var found = instance != null && _resolved?.Contains(instance) == true;
                _resolved = null;
                return found;
            }
        }

        public object? GetService(Type serviceType) => Record(serviceType, provider.GetService(serviceType));
        public object GetRequiredService(Type serviceType) => Record(serviceType, provider.GetRequiredService(serviceType))!;
    }

    private sealed class KeyedFactoryProvider(IKeyedServiceProvider keyed, FactoryProvider? owner = null)
        : FactoryProvider(keyed, owner), IKeyedServiceProvider
    {
        public object? GetKeyedService(Type serviceType, object? serviceKey)
            => Record(serviceType, keyed.GetKeyedService(serviceType, serviceKey));
        public object GetRequiredKeyedService(Type serviceType, object? serviceKey)
            => Record(serviceType, keyed.GetRequiredKeyedService(serviceType, serviceKey))!;
    }

    internal void HoldCleanup() => Interlocked.Increment(ref _leases);

    internal async ValueTask CloseSessionAsync(string id)
    {
        try
        {
            if (_lifetime == RpcLifetime.Session && _instances.TryRemove(id, out var lazy) && lazy.IsValueCreated)
                await (await lazy.Value.ConfigureAwait(false)).DisposeAsync().ConfigureAwait(false);
        }
        finally { DropReference(); }
    }

    internal void Retire()
    {
        DropReference();
        _ = Task.Run(ReleaseAsync);
    }

    private async Task ReleaseAsync()
    {
        await _unused.Task.ConfigureAwait(false);
        Drain.Clear();
        Volatile.Write(ref _singleton, null);
        List<Exception>? failures = null;
        foreach (var key in _instances.Keys)
        {
            if (!_instances.TryRemove(key, out var lazy) || !lazy.IsValueCreated) continue;
            try { await (await lazy.Value.ConfigureAwait(false)).DisposeAsync().ConfigureAwait(false); }
            catch (Exception error) { (failures ??= []).Add(error); }
        }
        try { Assets.Release(ModuleHolder.Service); }
        catch (Exception error) { (failures ??= []).Add(error); }
        if (failures == null) Drain.Completion.TrySetResult();
        else Drain.Completion.TrySetException(failures);
    }
}

// A gateway receives its own lease. On a native session only the private
// dispatch owns this slot, and it cannot be reused until disposal has returned.
internal sealed class RpcServiceCall<T>(SharpLinkNode node) : IAsyncDisposable
{
    private int _disposed;
    private ActivatedService? _activated;
    private ServiceGeneration _service = null!;
    private NodePipeline _pipeline = null!;
    private string _identity = null!, _session = null!;
    private string? _tenant;
    private bool _stream;
    private RolloutWindow? _sample;
    private ServiceMethod _method = null!;
    internal T Instance => (T)_activated!.Instance;
    internal RpcGeneratedPreparedMethod Method => _method.Prepared;

    internal void Initialize(ServiceGeneration service, ServiceMethod method, string identity,
        string? tenant, string session, bool stream, NodePipeline pipeline, RolloutWindow? sample)
    {
        System.Diagnostics.Debug.Assert(_service == null && _activated == null);
        _disposed = 0;
        _service = service;
        _method = method;
        _identity = identity;
        _tenant = tenant;
        _session = session;
        _stream = stream;
        _pipeline = pipeline;
        _sample = sample;
    }

    internal ValueTask ExecuteAsync(IRpcGeneratedServerBridge bridge, long requestId, ReadOnlySequence<byte> arguments,
        IBufferWriter<byte>? output, CancellationToken token, in RpcGeneratedEntryDeadline entry)
    {
        var deadline = entry;
        if (_pipeline.Chain != null)
        {
            bridge = new InterceptingBridge(bridge);
            deadline = entry.WithTypedInterceptors(new(_pipeline.Chain, requestId, null, null));
        }
        return _method.Prepared.Execute(Instance!, bridge, _method.Descriptor, requestId, arguments, output, token, deadline);
    }

    // Only the terminal outcome counts. Activation and response encoding can
    // fail outside ExecuteAsync, and a gateway can finish before its handler.
    internal RolloutWindow? DetachHealth() => _sample == null ? null : Interlocked.Exchange(ref _sample, null);
    internal void CompleteHealth(Exception? failure, CancellationToken token, bool expired)
        => DetachHealth()?.Complete(failure, token, expired);

    internal ValueTask ActivateAsync(string sessionId)
    {
        if (_service.Singleton is not { } instance) return ActivateUncachedAsync(sessionId);
        _activated = instance;
        return default;
    }

    private async ValueTask ActivateUncachedAsync(string sessionId)
        => _activated = await _service.ActivateAsync(sessionId).ConfigureAwait(false);

    /// <summary>Releases this owner and waits for outstanding cleanup.</summary>
    public ValueTask DisposeAsync()
        => Interlocked.Exchange(ref _disposed, 1) == 0 ? DisposeOwnedAsync() : default;

    private async ValueTask DisposeOwnedAsync()
    {
        try
        {
            if (_activated is { NeedsRelease: true } owner) await owner.DisposeAsync().ConfigureAwait(false);
        }
        finally { Return(false); }
    }

    internal ValueTask ReleaseGatewayAsync(DeadlineCancellation execution)
    {
        if (!execution.DetachGatewayCaller()) return DisposeAsync();
        // Admission attached the pipeline to the gateway's parent deadline.
        // The child can outlive the response and its parent's release.
        if (_pipeline.Chain != null) execution.HoldPipeline(_pipeline);
        DeferRelease(execution);
        return default;
    }

    // A call-owned instance or scope keeps admission through its disposal.
    // Return true when the dispatch must replace its reusable slot.
    internal bool DeferRelease(DeadlineCancellation cancellation)
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return false;
        if (_activated is { NeedsRelease: true })
        {
            cancellation.HoldService(node, _service, _session, _stream, DisposeOwnedAsync);
            return true;
        }
        // Borrowed instances only need their session and generation pinned.
        cancellation.HoldService(node, _service, _session, _stream, null);
        Return(true);
        return false;
    }

    private void Return(bool deferred)
    {
        node.Return(_service, _method.Descriptor.MethodId, _identity, _tenant, _session, _stream, this, _pipeline, deferred);
        // A retired service, pipeline or method may own a collectible module.
        // Drop all generation references before waiting for the transport.
        _service = null!;
        _pipeline = null!;
        _activated = null;
        _sample = null;
        _identity = _session = null!;
        _tenant = null;
        _method = null!;
        if (!deferred) NodeTelemetry.Lease(-1);
    }
}
