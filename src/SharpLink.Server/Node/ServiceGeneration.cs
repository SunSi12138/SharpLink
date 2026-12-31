namespace SharpLink;

internal sealed class ActivatedService(object instance, bool owned, IServiceScope? scope) : IAsyncDisposable
{
    internal object Instance { get; } = instance;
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

internal sealed class ServiceGeneration
{
    private readonly IServiceProvider _services;
    private readonly Func<IServiceProvider, object> _factory;
    private readonly bool _owned;
    private readonly RpcLifetime _lifetime;
    private readonly ModuleAssets _assets;
    private readonly ConcurrentDictionary<string, Lazy<Task<ActivatedService>>> _instances = [];
    private readonly TaskCompletionSource _unused = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _leases = 1; // publication reference, dropped once at retirement
    internal readonly long Generation;
    internal readonly SharpLinkGeneratedContractDescriptor Contract;
    internal readonly ISharpLinkGeneratedAssemblyManifest Manifest;
    internal readonly FrozenDictionary<long, RpcGeneratedPreparedMethod> Methods;
    internal bool Portable => Manifest is ISharpLinkGeneratedSchemaManifest schema && schema.IsPortableContract(Contract.ContractType);
    internal readonly DrainCounter Drain = new();

    internal ServiceGeneration(long generation, IServiceProvider services, ModuleAssets assets, Type type,
        Func<IServiceProvider, object> factory, RpcLifetime lifetime, bool owned)
    {
        if (!Enum.IsDefined(lifetime)) throw new ArgumentOutOfRangeException(nameof(lifetime));
        var (manifest, codecs) = assets.Items[type.Assembly];
        Manifest = manifest;
        Contract = manifest.Contracts.SingleOrDefault(x => x.ContractType == type)
            ?? throw new RpcChangeException(RpcChangeCode.NotFound, $"No generated descriptor for '{type}'.");
        var stub = Contract.StubFactory(codecs);
        Methods = Contract.Methods.ToFrozenDictionary(x => x.MethodId, x =>
            stub.TryPrepareMethod(x.MethodId, out var method) && method.Descriptor == x.Invocation
                ? method : throw new RpcChangeException(RpcChangeCode.InvalidManifest, "Stub and manifest disagree."));
        (_services, _factory, _lifetime, _owned, Generation) = (services, factory, lifetime, owned, generation);
        _assets = assets.Retain();
    }

    internal void Acquire(bool stream)
    {
        Interlocked.Increment(ref _leases);
        Interlocked.Increment(ref Drain.Calls);
        if (stream) Interlocked.Increment(ref Drain.Streams);
    }

    internal void Release(bool stream)
    {
        if (stream) Interlocked.Decrement(ref Drain.Streams);
        Interlocked.Decrement(ref Drain.Calls);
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
        var cached = _instances.GetOrAdd(key, _ => new(CreateAsync));
        try
        {
            var owner = await cached.Value.ConfigureAwait(false);
            return new(owner.Instance, false, null);
        }
        catch { _instances.TryRemove(new(key, cached)); throw; }
    }

    private async Task<ActivatedService> CreateAsync()
    {
        var scope = _lifetime != RpcLifetime.Singleton ? _services.GetService<IServiceScopeFactory>()?.CreateScope() : null;
        try
        {
            var instance = _factory(scope?.ServiceProvider ?? _services);
            if (!Contract.ContractType.IsInstanceOfType(instance))
                throw new InvalidOperationException("Factory returned a null or incompatible instance.");
            return new(instance, _owned, scope);
        }
        catch
        {
            if (scope is IAsyncDisposable asyncScope) await asyncScope.DisposeAsync().ConfigureAwait(false);
            else scope?.Dispose();
            throw;
        }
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
        List<Exception>? failures = null;
        foreach (var key in _instances.Keys)
        {
            if (!_instances.TryRemove(key, out var lazy) || !lazy.IsValueCreated) continue;
            try { await (await lazy.Value.ConfigureAwait(false)).DisposeAsync().ConfigureAwait(false); }
            catch (Exception error) { (failures ??= []).Add(error); }
        }
        try { _assets.Release(); }
        catch (Exception error) { (failures ??= []).Add(error); }
        if (failures == null) Drain.Completion.TrySetResult();
        else Drain.Completion.TrySetException(failures);
    }
}

internal sealed class RpcServiceCall<T>(SharpLinkNode node, ServiceGeneration service, RpcGeneratedPreparedMethod method,
    string identity, string? tenant, string session, bool stream, NodePipeline pipeline, RolloutWindow? sample) : IAsyncDisposable
{
    private int _disposed;
    private ActivatedService? _activated;
    internal T Instance => (T)_activated!.Instance;
    internal RpcGeneratedPreparedMethod Method { get; } = method;
    internal ValueTask ExecuteAsync(IRpcGeneratedServerBridge bridge, long requestId, ReadOnlySequence<byte> arguments,
        IBufferWriter<byte>? output, CancellationToken token, in RpcGeneratedEntryDeadline entry)
    {
        var deadline = entry;
        if (pipeline.Chain != null)
        {
            bridge = new InterceptingBridge(bridge);
            deadline = entry.WithTypedInterceptors(new(pipeline.Chain, requestId, null, null));
        }
        return sample == null
            ? Method.Execute(Instance!, bridge, Method.Descriptor, requestId, arguments, output, token, deadline)
            : MeasureAsync();

        async ValueTask MeasureAsync()
        {
            var failed = false;
            try { await Method.Execute(Instance!, bridge, Method.Descriptor, requestId, arguments, output, token, deadline).ConfigureAwait(false); }
            catch { failed = true; throw; }
            finally
            {
                var call = deadline.GetCallContextValue();
                var expired = call.Clock != null && call.Deadline.IsExpired(call.Clock);
                if (expired || !token.IsCancellationRequested) node.RecordHealth(sample!, failed || expired);
            }
        }
    }

    internal async ValueTask ActivateAsync(string sessionId)
        => _activated = await service.ActivateAsync(sessionId).ConfigureAwait(false);

    /// <summary>Releases this owner and waits for outstanding cleanup.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { if (_activated != null) await _activated.DisposeAsync().ConfigureAwait(false); }
        finally { pipeline.Leave(stream); node.Return(service, Method.Descriptor.MethodId, identity, tenant, session, stream); }
    }
}
