using System.Runtime.CompilerServices;

namespace SharpLink.Server;

internal sealed class ServiceRegistrationDefinition
{
    private readonly Func<IServiceProvider, object>? _factory;
    private readonly object? _instance;
    private readonly bool _callerOwned;

    internal ServiceRegistrationDefinition(
        Type contractType,
        IRpcStub stub,
        SharpLinkServiceLifetime lifetime,
        Func<IServiceProvider, object>? factory,
        object? instance,
        bool callerOwned)
    {
        ContractType = contractType ?? throw new ArgumentNullException(nameof(contractType));
        Stub = stub ?? throw new ArgumentNullException(nameof(stub));
        Lifetime = lifetime;
        _factory = factory;
        _instance = instance;
        _callerOwned = callerOwned;
    }

    internal Type ContractType { get; }
    internal IRpcStub Stub { get; }
    internal SharpLinkServiceLifetime Lifetime { get; }

    internal ServiceRegistration Build(
        IServiceProvider serviceProvider,
        SharpLinkDynamicModule? module = null)
    {
        ArgumentNullException.ThrowIfNull(serviceProvider);
        if (_instance is not null)
        {
            return ServiceRegistration.CreateSingleton(
                ContractType,
                Stub,
                _instance,
                ownsService: !_callerOwned,
                module);
        }

        var factory = _factory ?? throw new InvalidOperationException("Service factory is not configured.");
        if (Lifetime == SharpLinkServiceLifetime.Singleton)
        {
            return ServiceRegistration.CreateSingletonFactory(
                ContractType,
                Stub,
                serviceProvider,
                factory,
                ownsService: true,
                module);
        }

        var scopeFactory = serviceProvider.GetService<IServiceScopeFactory>() ??
            throw new InvalidOperationException(
                "Connection and Call SharpLink services require an IServiceScopeFactory.");
        return Lifetime == SharpLinkServiceLifetime.Connection
            ? ServiceRegistration.CreateConnection(
                ContractType, Stub, scopeFactory, factory, disposeService: true, module)
            : ServiceRegistration.CreatePerCall(
                ContractType, Stub, scopeFactory, factory, disposeService: true, module);
    }
}

internal sealed partial class ServiceRegistration : IAsyncDisposable
{
    private object? _singleton;
    private readonly bool _ownsSingleton;
    private readonly IServiceProvider? _rootProvider;
    private readonly IServiceScopeFactory? _scopeFactory;
    private readonly Func<IServiceProvider, object>? _factory;
    private readonly bool _disposeScopedService;
    private readonly Lock? _singletonGate;
    private readonly bool _hasModule;
    private int _disposed;

    private ServiceRegistration(
        Type contractType,
        IRpcStub stub,
        SharpLinkServiceLifetime lifetime,
        object? singleton,
        bool ownsSingleton,
        IServiceProvider? rootProvider,
        IServiceScopeFactory? scopeFactory,
        Func<IServiceProvider, object>? factory,
        bool disposeScopedService,
        SharpLinkDynamicModule? module)
    {
        ContractType = contractType;
        Stub = stub;
        Lifetime = lifetime;
        _singleton = singleton;
        _ownsSingleton = ownsSingleton;
        _rootProvider = rootProvider;
        _scopeFactory = scopeFactory;
        _factory = factory;
        _disposeScopedService = disposeScopedService;
        Module = module;
        _hasModule = Module is not null;
        if (_hasModule)
            _queuedWeakIdentity = new WeakReference<ServiceRegistration>(this);
        _singletonGate = lifetime == SharpLinkServiceLifetime.Singleton ? new Lock() : null;
    }

    internal Type ContractType { get; }
    internal IRpcStub Stub { get; }
    internal SharpLinkServiceLifetime Lifetime { get; }
    internal SharpLinkDynamicModule? Module { get; }
    private readonly Guid _nStaticRegistration = Guid.NewGuid();
    private FrozenDictionary<long, int> _preparedMethods = FrozenDictionary<long, int>.Empty;
    private PreparedMethodFacts[] _preparedFacts = [];
    private RpcGeneratedMethodExecutor[] _preparedExecutors = [];
    private RpcMetricIdentity[] _preparedMetricIdentities = [];
    internal RpcHash128 RegisteredContractFingerprint { get; private set; }
    internal bool IsPortableContract { get; private set; }
    internal VersionTarget VersionTarget => Module is { } module
        ? new(module.VersionRegistration, module.VersionPublication)
        : new(_nStaticRegistration, 1);

    internal void PrepareContractMethods(ISharpLinkGeneratedAssemblyManifest manifest,
        SharpLinkGeneratedContractDescriptor contract)
    {
        var methods = new Dictionary<long, int>(contract.Methods.Count);
        var facts = new PreparedMethodFacts[contract.Methods.Count];
        var executors = new RpcGeneratedMethodExecutor[contract.Methods.Count];
        var metricIdentities = new RpcMetricIdentity[contract.Methods.Count];
        var slot = 0;
        foreach (var declared in contract.Methods)
        {
            var method = declared.Invocation;
            if (!Stub.TryPrepareMethod(declared.MethodId, out var prepared) || prepared.Execute is null ||
                prepared.Descriptor != method)
                throw new InvalidOperationException("The private registration needs exact generated method facts.");
            methods.Add(method.MethodId, slot);
            facts[slot] = new(method, slot, !HasModule && Lifetime == SharpLinkServiceLifetime.Singleton &&
                method.Kind == RpcMethodKind.Unary && prepared.CanOmitCallContext,
                prepared.UsesCallContextValue, prepared.SupportsUnaryInterception);
            metricIdentities[slot] = new RpcMetricIdentity(method);
            executors[slot++] = prepared.Execute;
        }
        _preparedFacts = facts;
        _preparedExecutors = executors;
        _preparedMetricIdentities = metricIdentities;
        _preparedMethods = methods.ToFrozenDictionary();
        RegisteredContractFingerprint = manifest.RpcAssemblyHash;
        _contractDescriptor = contract;
        _schemaSource = manifest as ISharpLinkGeneratedSchemaManifest;
        IsPortableContract = _schemaSource?.IsPortableContract(ContractType) == true;
    }

    internal FrozenDictionary<long, int> PreparedMethods => _preparedMethods;

    // Executors and facts share the exact registration's immutable slot numbering.
    // Session routes retain only that index, never a service, stub or generated delegate.
    internal PreparedMethodFacts ForDispatch(int executorSlot)
    {
        var facts = _preparedFacts[executorSlot];
        return facts.CanOmitCallContext && Volatile.Read(ref _singleton) is null
            ? facts with { CanOmitCallContext = false } : facts;
    }

    internal bool TryGetPreparedMethod(long method, out PreparedMethodFacts facts)
    {
        if (!_preparedMethods.TryGetValue(method, out var executorSlot))
        {
            facts = default;
            return false;
        }
        // A lazy factory is application code too. Keep its entry guard and snapshot until it publishes the singleton.
        facts = ForDispatch(executorSlot);
        return true;
    }

    // The slot is local to the exact registration which supplied the facts.
    internal RpcGeneratedMethodExecutor GetPreparedExecutor(int slot) => _preparedExecutors[slot];
    internal RpcMetricIdentity GetPreparedMethodMetricIdentity(int slot) => _preparedMetricIdentities[slot];
    // One immutable weak identity per dynamic registration. Queued attempts borrow it without
    // allocating a weak handle, and the identity never owns the registration's lifetime.
    private readonly WeakReference<ServiceRegistration>? _queuedWeakIdentity;
    internal WeakReference<ServiceRegistration> QueuedWeakIdentity => _queuedWeakIdentity!;
    internal bool HasModule => _hasModule;
    internal CancellationToken ModuleCancellation => _hasModule ? Module!.ForcedCancellation : CancellationToken.None;
    internal bool AcceptsCalls => !_hasModule || Module!.State == SharpLinkDynamicModuleState.Running;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryGetStaticSingleton(out object service)
        => TryGetStaticSingleton(generatedBridge: null, requestId: 0, out service);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryGetStaticSingleton(
        IRpcGeneratedServerBridge? generatedBridge,
        long requestId,
        out object service, SharpLinkCallContextSnapshot? callContext = null)
    {
        if (_hasModule || Lifetime != SharpLinkServiceLifetime.Singleton)
        {
            service = null!;
            return false;
        }

        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        service = Volatile.Read(ref _singleton) ?? GetOrCreateSingleton(generatedBridge, requestId, callContext);
        return true;
    }

    // The caller already holds the exact dynamic execution lease.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryGetAdmittedDynamicSingleton(
        IRpcGeneratedServerBridge generatedBridge, long requestId, out object service, SharpLinkCallContextSnapshot? callContext = null)
    {
        if (!_hasModule || Lifetime != SharpLinkServiceLifetime.Singleton)
        {
            service = null!;
            return false;
        }

        if (Volatile.Read(ref _disposed) != 0)
            throw CreateDisposedRegistrationException();
        service = Volatile.Read(ref _singleton) ?? GetOrCreateSingleton(generatedBridge, requestId, callContext);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryAcquireDynamicSingleton(
        bool isStream,
        out object service,
        out SharpLinkDynamicModuleLease moduleLease)
        => TryAcquireDynamicSingleton(
            isStream,
            generatedBridge: null,
            requestId: 0,
            out service,
            out moduleLease);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryAcquireDynamicSingleton(
        bool isStream,
        IRpcGeneratedServerBridge? generatedBridge,
        long requestId,
        out object service,
        out SharpLinkDynamicModuleLease moduleLease)
    {
        if (!_hasModule || Lifetime != SharpLinkServiceLifetime.Singleton)
        {
            service = null!;
            moduleLease = default;
            return false;
        }

        var module = Module!;
        if (Volatile.Read(ref _disposed) != 0)
            throw CreateDisposedRegistrationException();
        if (!module.TryAcquire(isStream, out moduleLease))
        {
            throw new SharpLinkException(
                SharpLinkErrorCode.Unavailable,
                "RPC module is draining");
        }

        service = Volatile.Read(ref _singleton) ?? GetOrCreateSingleton(generatedBridge, requestId);
        return true;
    }

    internal static ServiceRegistration CreateSingleton(
        Type contractType,
        IRpcStub stub,
        object service,
        bool ownsService,
        SharpLinkDynamicModule? module = null)
        => new(contractType, stub, SharpLinkServiceLifetime.Singleton, service, ownsService,
            null, null, null, false, module);

    internal static ServiceRegistration CreateSingletonFactory(
        Type contractType,
        IRpcStub stub,
        IServiceProvider serviceProvider,
        Func<IServiceProvider, object> factory,
        bool ownsService,
        SharpLinkDynamicModule? module = null)
        => new(contractType, stub, SharpLinkServiceLifetime.Singleton, null, ownsService,
            serviceProvider, null, factory, false, module);

    internal static ServiceRegistration CreateConnection(
        Type contractType,
        IRpcStub stub,
        IServiceScopeFactory scopeFactory,
        Func<IServiceProvider, object> factory,
        bool disposeService,
        SharpLinkDynamicModule? module = null)
        => new(contractType, stub, SharpLinkServiceLifetime.Connection, null, false,
            null, scopeFactory, factory, disposeService, module);

    internal static ServiceRegistration CreatePerCall(
        Type contractType,
        IRpcStub stub,
        IServiceScopeFactory scopeFactory,
        Func<IServiceProvider, object> factory,
        bool disposeService,
        SharpLinkDynamicModule? module = null)
        => new(contractType, stub, SharpLinkServiceLifetime.Call, null, false,
            null, scopeFactory, factory, disposeService, module);

    internal ValueTask<ServiceLease> AcquireAsync(ServerConnectionState connection, bool isStream)
        => AcquireAsync(connection, isStream, generatedBridge: null, requestId: 0);

    internal ValueTask<ServiceLease> AcquireAsync(
        ServerConnectionState connection,
        bool isStream,
        IRpcGeneratedServerBridge? generatedBridge,
        long requestId)
    {
        if (Volatile.Read(ref _disposed) != 0)
            throw CreateDisposedRegistrationException();
        SharpLinkDynamicModuleLease moduleLease = default;
        if (_hasModule && !Module!.TryAcquire(isStream, out moduleLease))
        {
            return ValueTask.FromException<ServiceLease>(new SharpLinkException(
                SharpLinkErrorCode.Unavailable,
                "RPC module is draining"));
        }

        return AcquireAdmittedServiceAsync(connection, generatedBridge, requestId, moduleLease);
    }

    // Takes ownership of the module lease, including when activation fails.
    internal ValueTask<ServiceLease> AcquireAdmittedServiceAsync(
        ServerConnectionState connection,
        IRpcGeneratedServerBridge? generatedBridge,
        long requestId,
        SharpLinkDynamicModuleLease moduleLease, SharpLinkCallContextSnapshot? callContext = null,
        in ServerDispatchPermit requestOwner = default)
    {
        try
        {
            if (Volatile.Read(ref _disposed) != 0)
                throw CreateDisposedRegistrationException();
            if (_rootProvider is not null)
                return ValueTask.FromResult(new ServiceLease(
                    GetOrCreateSingleton(generatedBridge, requestId, callContext),
                    moduleLease: moduleLease));
            if (Lifetime == SharpLinkServiceLifetime.Connection)
                return connection.AcquireServiceAsync(this, moduleLease, generatedBridge, requestId, callContext,
                    in requestOwner);
            return AcquirePerCallAsync(moduleLease, generatedBridge, requestId, callContext);
        }
        catch
        {
            moduleLease.Dispose();
            throw;
        }
    }

    internal ValueTask<ConnectionServiceInstance> CreateConnectionServiceAsync()
        => CreateConnectionServiceAsync(generatedBridge: null, requestId: 0);

    internal async ValueTask<ConnectionServiceInstance> CreateConnectionServiceAsync(
        IRpcGeneratedServerBridge? generatedBridge,
        long requestId, SharpLinkCallContextSnapshot? callContext = null)
    {
        EnsureUserCodeEntry(generatedBridge, requestId, callContext);
        var scope = (_scopeFactory ?? throw new InvalidOperationException("Service scope factory is unavailable."))
            .CreateScope();
        try
        {
            EnsureUserCodeEntry(generatedBridge, requestId, callContext);
            var service = (_factory ?? throw new InvalidOperationException("Service factory is unavailable."))
                .Invoke(scope.ServiceProvider) ??
                throw new InvalidOperationException("The SharpLink service factory returned null.");
            return new ConnectionServiceInstance(service, scope, _disposeScopedService);
        }
        catch (Exception activationException)
        {
            try
            {
                await ServiceLease.DisposeScopeAsync(scope).ConfigureAwait(false);
            }
            catch (Exception cleanupException)
            {
                throw new AggregateException(activationException, cleanupException);
            }
            throw;
        }
    }

    private async ValueTask<ServiceLease> AcquirePerCallAsync(
        SharpLinkDynamicModuleLease moduleLease,
        IRpcGeneratedServerBridge? generatedBridge,
        long requestId, SharpLinkCallContextSnapshot? callContext = null)
    {
        IServiceScope? scope = null;
        try
        {
            EnsureUserCodeEntry(generatedBridge, requestId, callContext);
            scope = (_scopeFactory ?? throw new InvalidOperationException("Service scope factory is unavailable."))
                .CreateScope();
            EnsureUserCodeEntry(generatedBridge, requestId, callContext);
            var service = (_factory ?? throw new InvalidOperationException("Service factory is unavailable."))
                .Invoke(scope.ServiceProvider) ??
                throw new InvalidOperationException("The SharpLink service factory returned null.");
            return new ServiceLease(service, scope, _disposeScopedService, moduleLease);
        }
        catch (Exception activationException)
        {
            try
            {
                if (scope is not null)
                    await ServiceLease.DisposeScopeAsync(scope).ConfigureAwait(false);
            }
            catch (Exception cleanupException)
            {
                throw new AggregateException(activationException, cleanupException);
            }
            finally
            {
                moduleLease.Dispose();
            }
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        // Scoped registrations never own a singleton and never enter GetOrCreateSingleton.
        var singletonGate = _singletonGate;
        if (singletonGate is null)
        {
            Interlocked.Exchange(ref _disposed, 1);
            return;
        }

        object? singleton;
        lock (singletonGate)
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            singleton = _singleton;
            _singleton = null;
        }
        if (_ownsSingleton && singleton is not null)
            await ServiceLease.DisposeServiceAsync(singleton).ConfigureAwait(false);
    }

    private object GetOrCreateSingleton(
        IRpcGeneratedServerBridge? generatedBridge,
        long requestId, SharpLinkCallContextSnapshot? callContext = null)
    {
        var singleton = Volatile.Read(ref _singleton);
        if (singleton is not null)
            return singleton;

        lock (_singletonGate!)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            singleton = _singleton;
            if (singleton is not null)
                return singleton;
            EnsureUserCodeEntry(generatedBridge, requestId, callContext);
            singleton = (_factory ?? throw new InvalidOperationException("Service factory is unavailable."))
                .Invoke(_rootProvider!) ??
                throw new InvalidOperationException("The SharpLink service factory returned null.");
            Volatile.Write(ref _singleton, singleton);
            return singleton;
        }
    }

    private static void EnsureUserCodeEntry(
        IRpcGeneratedServerBridge? generatedBridge,
        long requestId, SharpLinkCallContextSnapshot? callContext = null)
        => generatedBridge?.EnsureUserCodeEntry(requestId, callContext);

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private Exception CreateDisposedRegistrationException()
    {
        if (_hasModule && Module!.State != SharpLinkDynamicModuleState.Running)
            return new SharpLinkException(SharpLinkErrorCode.Unavailable, "RPC module is draining");
        return new ObjectDisposedException(GetType().FullName);
    }
}

internal sealed class ConnectionServiceInstance : IAsyncDisposable
{
    private readonly IServiceScope _scope;
    private readonly bool _disposeService;
    private int _disposed;

    internal ConnectionServiceInstance(object service, IServiceScope scope, bool disposeService)
    {
        Service = service;
        _scope = scope;
        _disposeService = disposeService;
    }

    internal object Service { get; }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        Exception? serviceException = null;
        try
        {
            if (_disposeService)
                await ServiceLease.DisposeServiceAsync(Service).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            serviceException = exception;
        }
        Exception? scopeException = null;
        try
        {
            await ServiceLease.DisposeScopeAsync(_scope).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            scopeException = exception;
        }
        if (serviceException is not null && scopeException is not null)
            throw new AggregateException(serviceException, scopeException);
        if (serviceException is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(serviceException).Throw();
        if (scopeException is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(scopeException).Throw();
    }
}

internal readonly partial struct ServiceLease : IAsyncDisposable
{
    private readonly IServiceScope? _scope;
    private readonly bool _disposeService;
    private readonly SharpLinkDynamicModuleLease _moduleLease;

    internal ServiceLease(
        object service,
        IServiceScope? scope = null,
        bool disposeService = false,
        SharpLinkDynamicModuleLease moduleLease = default)
    {
        Service = service ?? throw new ArgumentNullException(nameof(service));
        _scope = scope;
        _disposeService = disposeService;
        _moduleLease = moduleLease;
    }

    internal object Service { get; }
    internal bool RequiresDisposal => _scope is not null || _moduleLease.IsAcquired;

    public async ValueTask DisposeAsync()
    {
        Exception? serviceException = null;
        try
        {
            if (_scope is not null && _disposeService)
                await DisposeServiceAsync(Service).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            serviceException = exception;
        }

        Exception? scopeException = null;
        try
        {
            if (_scope is not null)
                await DisposeScopeAsync(_scope).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            scopeException = exception;
        }
        finally
        {
            _moduleLease.Dispose();
        }

        if (serviceException is not null && scopeException is not null)
            throw new AggregateException(serviceException, scopeException);
        if (serviceException is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(serviceException).Throw();
        if (scopeException is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(scopeException).Throw();
    }

    internal static ValueTask DisposeServiceAsync(object service)
    {
        if (service is IAsyncDisposable asyncDisposable)
            return asyncDisposable.DisposeAsync();
        if (service is IDisposable disposable)
            disposable.Dispose();
        return ValueTask.CompletedTask;
    }

    internal static ValueTask DisposeScopeAsync(IServiceScope scope)
    {
        if (scope is IAsyncDisposable asyncDisposable)
            return asyncDisposable.DisposeAsync();
        scope.Dispose();
        return ValueTask.CompletedTask;
    }
}
