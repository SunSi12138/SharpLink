namespace SharpLink.Server;

/// <summary>Configures transports, services, security, limits, and runtime behavior for a SharpLink server.</summary>
public sealed partial class SharpLinkServerBuilder : IDisposable
{
    private const string ConsumedBuilderMessage = "This SharpLink builder has already been consumed.";

    private readonly object _configurationGate = new();
    private readonly SharpLinkRuntimeContextBuilder _runtimeContextBuilder = new();
    private readonly HashSet<Type> _enabledServices = [];
    private readonly HashSet<Type> _excludedServices = [];
    private readonly Dictionary<Type, ReplacementServiceDefinition> _replacementServices = [];

    private BuilderState _state;
    private IServerTransportListener? _transport;
    private ServerRuntimeResources? _pendingResources;
    private TimeSpan _heartbeatCheckInterval = TimeSpan.FromSeconds(10);
    private TimeSpan _heartbeatTimeout = TimeSpan.FromSeconds(30);
    private RpcSessionFlushOptions? _rpcSessionFlushOptions;
    private bool _automaticServiceRegistration = true;
    private IServiceProvider? _serviceProvider;
    private ILoggerFactory? _loggerFactory;
    private ISharpLinkServerAuthenticator? _authenticator;
    private bool _authenticationRequired;
    private bool _allowUnencrypted;
    private bool _allowUnauthenticated;
    private IRpcExceptionMapper? _exceptionMapper;
    private bool _includeExceptionDetails;
    private SharpLinkAdmissionControlOptions? _admissionControlOptions;
    private SharpLinkConnectionAdmissionOptions? _connectionAdmissionOptions;

    private SharpLinkServerBuilder() { }

    /// <summary>Creates a server builder with safe runtime and heartbeat defaults.</summary>
    public static SharpLinkServerBuilder Create() => new();

    /// <summary>Gets the currently configured server transport listener.</summary>
    public IServerTransportListener? Transport
    {
        get
        {
            lock (_configurationGate)
                return _transport;
        }
    }

    /// <summary>Uses a server listener owned by the built server.</summary>
    public SharpLinkServerBuilder UseTransport(IServerTransportListener transport)
    {
        Configure(() =>
        {
            ArgumentNullException.ThrowIfNull(transport);
            if (_transport is not null)
                throw new InvalidOperationException("A Server transport has already been configured for this builder.");
            _transport = transport;
        });
        return this;
    }

    /// <summary>Configures an instance-scoped server authenticator.</summary>
    public SharpLinkServerBuilder UseAuthenticator(ISharpLinkServerAuthenticator authenticator)
    {
        Configure(() =>
        {
            ArgumentNullException.ThrowIfNull(authenticator);
            _authenticator = authenticator;
        });
        return this;
    }

    /// <summary>Requires authentication and fails <see cref="Build"/> when no authenticator is registered.</summary>
    public SharpLinkServerBuilder RequireAuthentication()
    {
        Configure(() => _authenticationRequired = true);
        return this;
    }

    /// <summary>Explicitly allows a non-loopback TCP listener to use plaintext instead of TLS.</summary>
    public SharpLinkServerBuilder AllowUnencrypted()
    {
        Configure(() => _allowUnencrypted = true);
        return this;
    }

    /// <summary>Explicitly allows a non-loopback TCP listener to run without required authentication.</summary>
    public SharpLinkServerBuilder AllowUnauthenticated()
    {
        Configure(() => _allowUnauthenticated = true);
        return this;
    }

    /// <summary>Changes a configured TCP listener to bind to the supplied address.</summary>
    public SharpLinkServerBuilder ListenOn(IPAddress address)
    {
        Configure(() =>
        {
            ArgumentNullException.ThrowIfNull(address);
            if (_transport is not SocketServerTransportListener socket)
                throw new InvalidOperationException("A TCP transport must be configured before changing the listen address.");
            socket.ConfigureListenAddress(address);
        });
        return this;
    }

    /// <summary>Configures TLS for the currently configured TCP listener.</summary>
    public SharpLinkServerBuilder UseTls(
        SslServerAuthenticationOptions tlsOptions,
        TimeSpan? tlsHandshakeTimeout = null)
    {
        Configure(() =>
        {
            ArgumentNullException.ThrowIfNull(tlsOptions);
            if (_transport is not SocketServerTransportListener socket)
                throw new InvalidOperationException("TLS can only be configured for a TCP transport.");
            socket.ConfigureTls(tlsOptions, tlsHandshakeTimeout);
        });
        return this;
    }

    /// <summary>Configures an instance-scoped business exception mapper.</summary>
    public SharpLinkServerBuilder UseExceptionMapper(IRpcExceptionMapper exceptionMapper)
    {
        Configure(() =>
        {
            ArgumentNullException.ThrowIfNull(exceptionMapper);
            _exceptionMapper = exceptionMapper;
        });
        return this;
    }

    /// <summary>Includes service exception messages in default Internal responses. Disabled by default.</summary>
    public SharpLinkServerBuilder EnableDetailedErrors(bool enabled = true)
    {
        Configure(() => _includeExceptionDetails = enabled);
        return this;
    }

    /// <summary>Configures instance-scoped runtime behavior.</summary>
    public SharpLinkServerBuilder UseRuntime(Action<SharpLinkRuntimeOptions> configure)
    {
        Configure(() =>
        {
            ArgumentNullException.ThrowIfNull(configure);
            _runtimeContextBuilder.Configure(configure);
        });
        return this;
    }

    /// <summary>Uses an application-owned time source for the built server. The server never disposes it.</summary>
    public SharpLinkServerBuilder UseTimeProvider(TimeProvider timeProvider)
    {
        Configure(() =>
        {
            ArgumentNullException.ThrowIfNull(timeProvider);
            _runtimeContextBuilder.UseTimeProvider(timeProvider);
        });
        return this;
    }

    /// <summary>
    /// Uses an isolated generated-manifest source for this Server build. The source is queried once
    /// by Compile and is not retained by the resulting Server.
    /// </summary>
    internal SharpLinkServerBuilder UseGeneratedManifestSource(IGeneratedManifestSource source)
    {
        Configure(() => _runtimeContextBuilder.UseGeneratedManifestSource(source));
        return this;
    }

    /// <summary>Enables bounded active admission control for calls accepted by this server.</summary>
    public SharpLinkServerBuilder UseAdmissionControl(Action<SharpLinkAdmissionControlOptions> configure)
    {
        Configure(() =>
        {
            ArgumentNullException.ThrowIfNull(configure);
            if (_admissionControlOptions is not null)
                throw new InvalidOperationException("Admission control has already been configured for this builder.");
            var options = new SharpLinkAdmissionControlOptions();
            configure(options);
            options.Validate();
            _admissionControlOptions = options;
        });
        return this;
    }

    /// <summary>
    /// Configures the pre-call connection resource bounds for this server: the maximum
    /// simultaneously live accepted connections and the maximum simultaneously handshaking
    /// connections. Over-limit connections are rejected (closed) immediately.
    /// </summary>
    public SharpLinkServerBuilder UseConnectionAdmission(Action<SharpLinkConnectionAdmissionOptions> configure)
    {
        Configure(() =>
        {
            ArgumentNullException.ThrowIfNull(configure);
            if (_connectionAdmissionOptions is not null)
                throw new InvalidOperationException("Connection admission has already been configured for this builder.");
            var options = new SharpLinkConnectionAdmissionOptions();
            configure(options);
            options.Validate();
            _connectionAdmissionOptions = options;
        });
        return this;
    }

    /// <summary>Uses the supplied application-owned logger factory.</summary>
    public SharpLinkServerBuilder UseLoggerFactory(ILoggerFactory loggerFactory)
    {
        Configure(() =>
        {
            ArgumentNullException.ThrowIfNull(loggerFactory);
            _loggerFactory = loggerFactory;
        });
        return this;
    }

    /// <summary>Configures the instance-owned outbound buffer pool.</summary>
    public SharpLinkServerBuilder UseBufferWriterPool(Action<BufferWriterPoolOptions> configure)
    {
        Configure(() =>
        {
            ArgumentNullException.ThrowIfNull(configure);
            _runtimeContextBuilder.ConfigureBufferPool(configure);
        });
        return this;
    }

    /// <summary>Configures striped state-store concurrency for this server.</summary>
    public SharpLinkServerBuilder UseStateStoreConcurrency(Action<RuntimeConcurrencyOptions> configure)
    {
        Configure(() =>
        {
            ArgumentNullException.ThrowIfNull(configure);
            _runtimeContextBuilder.ConfigureStateStores(configure);
        });
        return this;
    }

    /// <summary>Configures the heartbeat inspection interval and peer-inactivity timeout.</summary>
    public SharpLinkServerBuilder UseHeartbeat(TimeSpan checkInterval, TimeSpan timeout)
    {
        Configure(() =>
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(checkInterval, TimeSpan.Zero);
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero);
            if (timeout <= checkInterval)
                throw new ArgumentException("Heartbeat timeout must be greater than check interval.");
            _heartbeatCheckInterval = checkInterval;
            _heartbeatTimeout = timeout;
        });
        return this;
    }

    /// <summary>Configures how often the server checks sessions for heartbeat timeout.</summary>
    public SharpLinkServerBuilder UseHeartbeatCheckInterval(TimeSpan checkInterval)
    {
        Configure(() =>
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(checkInterval, TimeSpan.Zero);
            if (_heartbeatTimeout <= checkInterval)
                throw new ArgumentException("Heartbeat timeout must be greater than check interval.");
            _heartbeatCheckInterval = checkInterval;
        });
        return this;
    }

    /// <summary>Configures how long peer inactivity is allowed before a session is closed.</summary>
    public SharpLinkServerBuilder UseHeartbeatTimeout(TimeSpan timeout)
    {
        Configure(() =>
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero);
            if (timeout <= _heartbeatCheckInterval)
                throw new ArgumentException("Heartbeat timeout must be greater than check interval.");
            _heartbeatTimeout = timeout;
        });
        return this;
    }

    /// <summary>Enables bounded send coalescing by byte threshold and maximum latency.</summary>
    public SharpLinkServerBuilder UseRpcSessionFlush(int flushSizeThreshold, TimeSpan maxLatency)
    {
        Configure(() => _rpcSessionFlushOptions = RpcSessionFlushOptions.Create(flushSizeThreshold, maxLatency));
        return this;
    }

    /// <summary>Configures per-server protocol safety limits.</summary>
    public SharpLinkServerBuilder UseProtocol(Action<SharpLinkProtocolOptions> configure)
    {
        Configure(() =>
        {
            ArgumentNullException.ThrowIfNull(configure);
            _runtimeContextBuilder.Configure(options => configure(options.Protocol));
        });
        return this;
    }

    /// <summary>Validates configuration, freezes generated services, and creates the server.</summary>
    /// <returns>A server that owns its configured transport and internal runtime resources.</returns>
    public ISharpLinkServer Build() => Materialize(CompileForBuild());

    // Hosting observes the same frozen listener as the build, before ownership transfer or rollback.
    internal ISharpLinkServer BuildWithTransportCapture(Action<IServerTransportListener?> captureTransport)
        => Materialize(CompileForBuildCore(captureTransport));

    private ServerBuildPlan CompileForBuild() => CompileForBuildCore(null);

    private ServerBuildPlan CompileForBuildCore(Action<IServerTransportListener?>? captureTransport)
    {
        BeginBuild();
        try
        {
            captureTransport?.Invoke(_transport);
            var plan = CompilePlan();
            lock (_configurationGate)
                _pendingResources = plan.Resources;
            return plan;
        }
        catch (Exception buildException)
        {
            try
            {
                DisposeUnbuiltResources();
            }
            catch (Exception cleanupException)
            {
                throw new AggregateException(buildException, cleanupException);
            }
            throw;
        }
    }

    private ServerBuildPlan CompilePlan()
    {
        var transport = _transport ?? throw new InvalidOperationException("Transport must be set before building the server.");
        if (_authenticationRequired && _authenticator is null)
            throw new InvalidOperationException("RequireAuthentication needs an ISharpLinkServerAuthenticator.");
        ValidateTransportSecurity(transport);

        var runtimeContext = _runtimeContextBuilder.Compile();
        var manifests = runtimeContext.GeneratedManifests;
        var services = CompileServicePlan(
            manifests,
            _automaticServiceRegistration,
            _enabledServices.ToFrozenSet(),
            _excludedServices.ToFrozenSet(),
            [.. _replacementServices]);

        return new ServerBuildPlan(
            new ServerRuntimeResources(transport),
            runtimeContext,
            services,
            _responseCompressionPolicy,
            _heartbeatCheckInterval,
            _heartbeatTimeout,
            _rpcSessionFlushOptions,
            _loggerFactory ?? NullLoggerFactory.Instance,
            _authenticator,
            _authenticationRequired,
            _exceptionMapper ?? new DefaultRpcExceptionMapper(_includeExceptionDetails),
            _serviceProvider,
            _admissionControlOptions?.CloneValidated(),
            _connectionAdmissionOptions?.CloneValidated() ??
                new SharpLinkConnectionAdmissionOptions().CloneValidated())
        { UnaryInterceptors = [.. _unaryInterceptors] };
    }

    private void ValidateTransportSecurity(IServerTransportListener transport)
    {
        if (transport is not SocketServerTransportListener socket ||
            socket.LocalEndPoint is not IPEndPoint ipEndPoint)
        {
            return;
        }

        if (!IsLoopback(ipEndPoint.Address))
        {
            if (!socket.UsesTls && !_allowUnencrypted)
            {
                throw new InvalidOperationException(
                    "A non-loopback TCP listener without TLS requires an explicit AllowUnencrypted() opt-in.");
            }

            if (!_authenticationRequired && !_allowUnauthenticated)
            {
                throw new InvalidOperationException(
                    "A non-loopback TCP listener without required authentication requires an explicit AllowUnauthenticated() opt-in.");
            }
        }
    }

    private static bool IsLoopback(IPAddress address)
    {
        if (address.Equals(IPAddress.Loopback) ||
            address.Equals(IPAddress.IPv6Loopback))
        {
            return true;
        }

        var ipv4 = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        return ipv4.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork &&
               ipv4.GetAddressBytes()[0] == 127;
    }

    private ISharpLinkServer Materialize(ServerBuildPlan plan)
    {
        using var transaction = new SynchronousBuildTransaction();
        var materializationStarted = false;
        try
        {
            plan.BeginMaterialization();
            materializationStarted = true;
            plan.Resources.RegisterWith(transaction);
            var runtimeContext = transaction.Own(
                plan.RuntimeContext.Materialize(),
                static context => context.ReleaseEndpoint(),
                SynchronousBuildResourceMetadata.FrameworkOwned("Server runtime context"));
            if (plan.Resources.Transport is IPerformanceProfileAwareTransport profileAwareTransport)
                profileAwareTransport.BindPerformanceProfile(runtimeContext.PerformanceProfile);

            var serviceProvider = plan.CallerServiceProvider;
            IAsyncDisposable? ownedServiceProvider = null;
            if (serviceProvider is null)
            {
                var internalProvider = new ServiceCollection().BuildServiceProvider(
                    new ServiceProviderOptions { ValidateScopes = true });
                ownedServiceProvider = transaction.Own(
                    (IAsyncDisposable)internalProvider,
                    static provider => SharpLinkAsyncCleanup.DisposeSynchronously(provider),
                    SynchronousBuildResourceMetadata.FrameworkOwned("Server framework service provider"));
                serviceProvider = internalProvider;
            }
            else
            {
                transaction.Own(
                    serviceProvider,
                    cleanup: null,
                    metadata: SynchronousBuildResourceMetadata.CallerOwned("Server caller service provider"));
            }

            var staticManifests = plan.CreateStaticManifestSnapshot();
            var admissionController = transaction.Own(
                plan.AdmissionControlOptions is { } admissionOptions
                    ? SharpLinkAdmissionController.Create(
                        admissionOptions,
                        staticManifests,
                        runtimeContext.TimeProvider)
                    : SharpLinkAdmissionController.CreateDisabled(runtimeContext.TimeProvider),
                static controller => SharpLinkAsyncCleanup.DisposeSynchronously(controller),
                SynchronousBuildResourceMetadata.FrameworkOwned("Server admission state kernel"));

            var registrationsByContract = new Dictionary<long, ServiceRegistration>(plan.ServiceCount);
            for (var index = 0; index < plan.ServiceCount; index++)
            {
                var entry = plan.GetService(index);
                entry.Registration.ValidateDependencies(serviceProvider);
                var registration = transaction.Own(
                    entry.Registration.Materialize(
                        RpcGeneratedCodecResolver.GetProvider(runtimeContext, entry.Registration.ContractType.Assembly))
                        .Build(serviceProvider),
                    static value => SharpLinkAsyncCleanup.DisposeSynchronously(value),
                    SynchronousBuildResourceMetadata.FrameworkOwned("Server service registration"));
                registrationsByContract.Add(entry.ContractId, registration);
            }

            var services = registrationsByContract.ToFrozenDictionary();
            var logger = ResolveServerLogger(plan.LoggerFactory);
            var connectionAdmission = new ServerConnectionAdmission(
                plan.ConnectionAdmissionOptions.MaxConcurrentConnections,
                plan.ConnectionAdmissionOptions.MaxConcurrentHandshakes);
            var composition = new ServerRuntimeComposition(
                plan.Resources.Transport,
                services,
                plan.HeartbeatCheckInterval,
                plan.HeartbeatTimeout,
                logger,
                runtimeContext,
                plan.ResponseCompressionPolicy,
                plan.Authenticator,
                plan.AuthenticationRequired,
                runtimeContext.Protocol.CloneValidated(),
                plan.RpcSessionFlushOptions,
                plan.ExceptionMapper,
                new ServerServiceCleanup(services.Values, ownedServiceProvider),
                serviceProvider,
                staticManifests,
                admissionController,
                connectionAdmission,
                ServerShutdownPlan.Default,
                SharpLinkServer.CreateFrameworkTaskSupervisor(logger))
            { UnaryInterceptors = plan.UnaryInterceptors };
            var server = new SharpLinkServer(composition)
            {
                PeerPlan = _peerOptions is null ? null : new(_peerOptions, staticManifests, plan.LoggerFactory),
                SchemaPolicy = _schemaPublication
            };
            _peerOptions?.Registry.Attach(server);
            transaction.Commit();
            plan.Resources.MarkTransferred();
            CompleteBuild();
            return server;
        }
        catch (Exception buildException)
        {
            if (materializationStarted)
                plan.Resources.MarkRolledBack();
            CompleteBuild();
            if (materializationStarted)
            {
                transaction.Rollback(buildException);
                throw new System.Diagnostics.UnreachableException();
            }

            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(buildException).Throw();
            throw new System.Diagnostics.UnreachableException();
        }
    }

    internal static ILogger<SharpLinkServer> ResolveServerLogger(ILoggerFactory factory)
        => ReferenceEquals(factory, NullLoggerFactory.Instance)
            ? NullLogger<SharpLinkServer>.Instance
            : factory.CreateLogger<SharpLinkServer>();

    /// <summary>Abandons this builder and releases its configured listener before a build starts.</summary>
    /// <remarks>Repeated calls and calls during or after a build have no effect. Dispose the built server separately.</remarks>
    /// <exception cref="InvalidOperationException">Called inside this builder's configuration callback.</exception>
    public void Dispose()
    {
        EnsureOutsideConfiguration();
        DisposeUnbuiltResources(onlyIfMutable: true);
    }

    internal void DisposeUnbuiltResources() => DisposeUnbuiltResources(onlyIfMutable: false);

    private void DisposeUnbuiltResources(bool onlyIfMutable)
    {
        ServerRuntimeResources? resources;
        lock (_configurationGate)
        {
            if (_state == BuilderState.Consumed || (onlyIfMutable && _state != BuilderState.Mutable))
                return;

            resources = _pendingResources ?? (_transport is null ? null : new ServerRuntimeResources(_transport));
            _pendingResources = null;
            _transport = null;
            _state = BuilderState.Consumed;
        }

        resources?.DisposeUnmaterialized();
    }

    private void Configure(Action configure)
    {
        lock (_configurationGate)
        {
            EnsureMutable();
            configure();
        }
    }

    // Lock permits same-thread reentry. Do not start a transfer or synchronous
    // rollback while an outer options callback still holds the gate.
    private void EnsureOutsideConfiguration()
    {
        if (System.Threading.Monitor.IsEntered(_configurationGate))
            throw new InvalidOperationException("The builder cannot be built or disposed inside its configuration callback.");
    }

    private void BeginBuild()
    {
        EnsureOutsideConfiguration();
        lock (_configurationGate)
        {
            EnsureMutable();
            _state = BuilderState.Building;
        }
    }

    private void CompleteBuild()
    {
        lock (_configurationGate)
        {
            _transport = null;
            _pendingResources = null;
            _state = BuilderState.Consumed;
        }
    }

    private void EnsureMutable()
    {
        if (_state != BuilderState.Mutable)
            throw new InvalidOperationException(ConsumedBuilderMessage);
    }

    private enum BuilderState : byte
    {
        Mutable,
        Building,
        Consumed
    }
}
