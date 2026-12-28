namespace SharpLink.Client;

/// <summary>Configures and creates an independently owned SharpLink RPC client.</summary>
public sealed partial class SharpLinkClientBuilder
{
    private const string ConsumedBuilderMessage = "This SharpLink builder has already been consumed.";
    private static readonly TimeSpan RecommendedRequestTimeout = TimeSpan.FromSeconds(30);

    private readonly object _configurationGate = new();
    private readonly SharpLinkRuntimeContextBuilder _runtimeContextBuilder = new();
    private readonly List<ISharpLinkClientInterceptor> _interceptors = [];
    private readonly List<UnaryInterceptorStage> _unaryInterceptors = [];
    private readonly SharpLinkConnectionPoolOptions _connectionPool = new();
    private readonly SharpLinkClusterOptions _cluster = new();
    private readonly SharpLinkRetryOptions _retry = new();
    private readonly SharpLinkCircuitBreakerOptions _circuitBreaker = new();

    private BuilderState _state;
    private ClientTopologyDraft? _topology;
    private ClientRuntimeResources? _pendingResources;
    private ILoggerFactory? _loggerFactory;
    private ISharpLinkClientAuthenticator? _authenticator;
    private TimeSpan _heartbeatInterval = TimeSpan.FromSeconds(10);
    private TimeSpan _heartbeatTimeout = TimeSpan.FromSeconds(30);
    private ClientRequestTimeoutPolicy _requestTimeoutPolicy = ClientRequestTimeoutPolicy.Unspecified;
    private RpcSessionFlushOptions? _rpcSessionFlushOptions;
    private bool _connectionPoolConfigured;
    private bool _clusterConfigured;
    private SharpLinkLoadBalancingStrategy _loadBalancingStrategy = SharpLinkLoadBalancingStrategy.PowerOfTwoChoices;
    private bool _loadBalancingConfigured;
    private ISharpLinkEndpointSelector? _endpointSelector;
    private bool _retryConfigured;
    private ISharpLinkRetryPolicy? _retryPolicy;
    private ISharpLinkEndpointAdmissionPolicy? _endpointAdmissionPolicy;
    private bool _circuitBreakerConfigured;
    private ISharpLinkReconnectJitter _reconnectJitter = RandomSharpLinkReconnectJitter.Instance;
    private SharpLinkReconnectPolicy? _reconnectPolicy;

    /// <summary>Creates a client builder. A request-timeout policy must be selected before Build.</summary>
    public static SharpLinkClientBuilder Create() => new();

    /// <summary>Uses an outbound transport factory owned by the built client.</summary>
    /// <param name="transport">The factory used for initial connections and reconnects.</param>
    public SharpLinkClientBuilder UseTransport(IClientTransportFactory transport)
    {
        Configure(() =>
        {
            ArgumentNullException.ThrowIfNull(transport);
            SetTopology(new FixedTransportTopologyDraft(transport));
        });
        return this;
    }

    /// <summary>Gets the configured fixed transport factory when one has been selected.</summary>
    internal IClientTransportFactory? FixedTransportFactory
    {
        get
        {
            lock (_configurationGate)
                return _topology is FixedTransportTopologyDraft fixedTransport
                    ? fixedTransport.Transport
                    : null;
        }
    }

    /// <summary>Configures an instance-scoped client authentication payload provider.</summary>
    public SharpLinkClientBuilder UseAuthenticator(ISharpLinkClientAuthenticator authenticator)
    {
        Configure(() =>
        {
            ArgumentNullException.ThrowIfNull(authenticator);
            _authenticator = authenticator;
        });
        return this;
    }

    /// <summary>Adds an interceptor to the initial client pipeline in registration order. After Build, use <c>TryReplaceInterceptors</c> and inspect the result for runtime replacement.</summary>
    public SharpLinkClientBuilder AddInterceptor(ISharpLinkClientInterceptor interceptor)
    {
        Configure(() =>
        {
            ArgumentNullException.ThrowIfNull(interceptor);
            _interceptors.Add(interceptor);
        });
        return this;
    }

    /// <summary>Adds a typed interceptor to all generated Unary calls on the built Client.</summary>
    public SharpLinkClientBuilder AddUnaryInterceptor(ISharpLinkUnaryInterceptor interceptor)
    {
        ArgumentNullException.ThrowIfNull(interceptor);
        Configure(() => _unaryInterceptors.Add(new(interceptor)));
        return this;
    }

    /// <summary>Adds an around interceptor to generated calls on the built Client.</summary>
    public SharpLinkClientBuilder AddTypedInterceptor(ISharpLinkInterceptor interceptor)
    {
        ArgumentNullException.ThrowIfNull(interceptor);
        Configure(() => _unaryInterceptors.Add(new(interceptor)));
        return this;
    }

    /// <summary>Adds a global or exact-type typed interceptor in registration order.</summary>
    public SharpLinkClientBuilder AddTypedInterceptorRegistration(SharpLinkInterceptorRegistration registration)
    {
        ArgumentNullException.ThrowIfNull(registration);
        Configure(() => _unaryInterceptors.Add(registration.Stage));
        return this;
    }

    /// <summary>Adds a whole-call request transform to generated calls on the built Client.</summary>
    public SharpLinkClientBuilder AddRequestInterceptor(ISharpLinkRequestInterceptor interceptor)
    {
        ArgumentNullException.ThrowIfNull(interceptor);
        Configure(() => _unaryInterceptors.Add(new(interceptor)));
        return this;
    }

    /// <summary>Adds a whole-call transform to successful generated results on the built Client.</summary>
    public SharpLinkClientBuilder AddResponseInterceptor(ISharpLinkResponseInterceptor interceptor)
    {
        ArgumentNullException.ThrowIfNull(interceptor);
        Configure(() => _unaryInterceptors.Add(new(interceptor)));
        return this;
    }

    /// <summary>Uses an application-owned time source for the built client. The client never disposes it.</summary>
    public SharpLinkClientBuilder UseTimeProvider(TimeProvider timeProvider)
    {
        Configure(() =>
        {
            ArgumentNullException.ThrowIfNull(timeProvider);
            _runtimeContextBuilder.UseTimeProvider(timeProvider);
        });
        return this;
    }

    /// <summary>
    /// Uses an isolated generated-manifest source for this Client build. The source is queried once
    /// by Compile and is not retained by the resulting Client.
    /// </summary>
    internal SharpLinkClientBuilder UseGeneratedManifestSource(IGeneratedManifestSource source)
    {
        Configure(() => _runtimeContextBuilder.UseGeneratedManifestSource(source));
        return this;
    }

    /// <summary>Configures per-client protocol safety limits.</summary>
    public SharpLinkClientBuilder UseProtocol(Action<SharpLinkProtocolOptions> configure)
    {
        Configure(() =>
        {
            ArgumentNullException.ThrowIfNull(configure);
            _runtimeContextBuilder.Configure(options => configure(options.Protocol));
        });
        return this;
    }

    /// <summary>Uses the supplied application-owned logger factory.</summary>
    public SharpLinkClientBuilder UseLoggerFactory(ILoggerFactory loggerFactory)
    {
        Configure(() =>
        {
            ArgumentNullException.ThrowIfNull(loggerFactory);
            _loggerFactory = loggerFactory;
        });
        return this;
    }

    /// <summary>Configures the instance-owned outbound buffer pool.</summary>
    public SharpLinkClientBuilder UseBufferWriterPool(Action<BufferWriterPoolOptions> configure)
    {
        Configure(() =>
        {
            ArgumentNullException.ThrowIfNull(configure);
            _runtimeContextBuilder.ConfigureBufferPool(configure);
        });
        return this;
    }

    /// <summary>Configures striped state-store concurrency for this client.</summary>
    public SharpLinkClientBuilder UseStateStoreConcurrency(Action<RuntimeConcurrencyOptions> configure)
    {
        Configure(() =>
        {
            ArgumentNullException.ThrowIfNull(configure);
            _runtimeContextBuilder.ConfigureStateStores(configure);
        });
        return this;
    }

    /// <summary>Sets an application-owned logger factory only when none was explicitly configured.</summary>
    internal void UseLoggerFactoryIfUnset(ILoggerFactory loggerFactory)
    {
        Configure(() =>
        {
            ArgumentNullException.ThrowIfNull(loggerFactory);
            _loggerFactory ??= loggerFactory;
        });
    }

    /// <summary>Configures the heartbeat send interval and peer-liveness timeout.</summary>
    public SharpLinkClientBuilder UseHeartbeat(TimeSpan interval, TimeSpan timeout)
    {
        Configure(() =>
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(interval, TimeSpan.Zero);
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero);
            if (timeout <= interval)
                throw new ArgumentException("Heartbeat timeout must be greater than interval.");
            _heartbeatInterval = interval;
            _heartbeatTimeout = timeout;
        });
        return this;
    }

    /// <summary>Configures how often the client sends heartbeat frames.</summary>
    public SharpLinkClientBuilder UseHeartbeatInterval(TimeSpan interval)
    {
        Configure(() =>
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(interval, TimeSpan.Zero);
            if (_heartbeatTimeout <= interval)
                throw new ArgumentException("Heartbeat timeout must be greater than interval.");
            _heartbeatInterval = interval;
        });
        return this;
    }

    /// <summary>Configures how long peer inactivity is allowed before the connection is closed.</summary>
    public SharpLinkClientBuilder UseHeartbeatTimeout(TimeSpan timeout)
    {
        Configure(() =>
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero);
            if (timeout <= _heartbeatInterval)
                throw new ArgumentException("Heartbeat timeout must be greater than interval.");
            _heartbeatTimeout = timeout;
        });
        return this;
    }

    /// <summary>Uses the recommended 30-second client-wide request-timeout fallback.</summary>
    public SharpLinkClientBuilder UseRequestTimeout()
    {
        Configure(() => _requestTimeoutPolicy = ClientRequestTimeoutPolicy.Recommended(RecommendedRequestTimeout));
        return this;
    }

    /// <summary>Uses a custom client-wide request-timeout fallback.</summary>
    public SharpLinkClientBuilder UseRequestTimeout(TimeSpan timeout)
    {
        Configure(() => _requestTimeoutPolicy = ClientRequestTimeoutPolicy.Custom(timeout));
        return this;
    }

    /// <summary>Explicitly disables the client-wide request-timeout fallback.</summary>
    public SharpLinkClientBuilder DisableRequestTimeout()
    {
        Configure(() => _requestTimeoutPolicy = ClientRequestTimeoutPolicy.Disabled);
        return this;
    }

    internal void ApplyRequestTimeoutPolicyIfUnspecified(ClientRequestTimeoutPolicy policy)
    {
        if (!policy.IsSpecified)
            return;

        Configure(() =>
        {
            if (!_requestTimeoutPolicy.IsSpecified)
                _requestTimeoutPolicy = policy;
        });
    }

    /// <summary>Enables bounded send coalescing by byte threshold and maximum latency.</summary>
    public SharpLinkClientBuilder UseRpcSessionFlush(int flushSizeThreshold, TimeSpan maxLatency)
    {
        Configure(() => _rpcSessionFlushOptions = RpcSessionFlushOptions.Create(flushSizeThreshold, maxLatency));
        return this;
    }

    /// <summary>Configures the bounded connection pool for the selected endpoint.</summary>
    public SharpLinkClientBuilder UseConnectionPool(Action<SharpLinkConnectionPoolOptions> configure)
    {
        Configure(() =>
        {
            ArgumentNullException.ThrowIfNull(configure);
            configure(_connectionPool);
            _connectionPoolConfigured = true;
        });
        return this;
    }

    /// <summary>Uses one static endpoint and an endpoint-specific transport factory.</summary>
    public SharpLinkClientBuilder UseEndpoint(
        SharpLinkEndpoint endpoint,
        SharpLinkEndpointTransportFactory transportFactory)
    {
        Configure(() =>
        {
            ArgumentNullException.ThrowIfNull(endpoint);
            ArgumentNullException.ThrowIfNull(transportFactory);
            SetTopology(new StaticEndpointsTopologyDraft([endpoint], transportFactory));
        });
        return this;
    }

    /// <summary>Uses a static endpoint collection and an endpoint-specific transport factory.</summary>
    public SharpLinkClientBuilder UseEndpoints(
        IEnumerable<SharpLinkEndpoint> endpoints,
        SharpLinkEndpointTransportFactory transportFactory)
    {
        Configure(() =>
        {
            ArgumentNullException.ThrowIfNull(endpoints);
            ArgumentNullException.ThrowIfNull(transportFactory);
            SetTopology(new StaticEndpointsTopologyDraft(endpoints, transportFactory));
        });
        return this;
    }

    /// <summary>Uses a client-owned resolver to maintain a dynamic endpoint topology.</summary>
    public SharpLinkClientBuilder UseEndpointResolver(
        ISharpLinkEndpointResolver resolver,
        SharpLinkEndpointTransportFactory transportFactory)
    {
        Configure(() =>
        {
            ArgumentNullException.ThrowIfNull(resolver);
            ArgumentNullException.ThrowIfNull(transportFactory);
            SetTopology(new DynamicResolverTopologyDraft(resolver, transportFactory));
        });
        return this;
    }

    /// <summary>Uses the built-in DNS resolver for a dynamic TCP endpoint topology.</summary>
    public SharpLinkClientBuilder UseDnsEndpoints(
        string host,
        int port,
        SharpLinkEndpointTransportFactory transportFactory,
        Action<SharpLinkDnsResolverOptions>? configure = null)
    {
        Configure(() =>
        {
            EnsureTopologyAvailable(ClientTopologyKind.DynamicResolver);
            ArgumentException.ThrowIfNullOrWhiteSpace(host);
            if (port is < 1 or > 65535)
                throw new ArgumentOutOfRangeException(nameof(port));
            ArgumentNullException.ThrowIfNull(transportFactory);
            var options = new SharpLinkDnsResolverOptions();
            configure?.Invoke(options);
            var frozenOptions = options.CloneValidated();
            SetTopology(new DynamicResolverTopologyDraft(
                new SharpLinkDnsEndpointResolver(host, port, frozenOptions, BclSharpLinkDnsQuery.Instance),
                transportFactory));
        });
        return this;
    }

    /// <summary>Configures the bounded resources used only by a multi-endpoint static cluster.</summary>
    public SharpLinkClientBuilder UseCluster(Action<SharpLinkClusterOptions> configure)
    {
        Configure(() =>
        {
            ArgumentNullException.ThrowIfNull(configure);
            configure(_cluster);
            _clusterConfigured = true;
        });
        return this;
    }

    /// <summary>Selects a built-in static endpoint load-balancing strategy.</summary>
    public SharpLinkClientBuilder UseLoadBalancing(SharpLinkLoadBalancingStrategy strategy)
    {
        Configure(() =>
        {
            if (!Enum.IsDefined(strategy))
                throw new ArgumentOutOfRangeException(nameof(strategy));
            if (_endpointSelector is not null)
                throw new InvalidOperationException("A custom endpoint selector is already configured.");
            _loadBalancingStrategy = strategy;
            _loadBalancingConfigured = true;
        });
        return this;
    }

    /// <summary>Uses a custom static endpoint selector.</summary>
    public SharpLinkClientBuilder UseEndpointSelector(ISharpLinkEndpointSelector selector)
    {
        Configure(() =>
        {
            ArgumentNullException.ThrowIfNull(selector);
            if (_loadBalancingConfigured)
                throw new InvalidOperationException("A built-in endpoint load-balancing strategy is already configured.");
            _endpointSelector = selector;
        });
        return this;
    }

    /// <summary>Enables the built-in retry policy for explicitly idempotent unary calls.</summary>
    public SharpLinkClientBuilder UseRetry()
    {
        Configure(() =>
        {
            _retryConfigured = true;
            _retryPolicy = null;
        });
        return this;
    }

    /// <summary>Enables and configures the built-in retry policy for explicitly idempotent unary calls.</summary>
    public SharpLinkClientBuilder UseRetry(Action<SharpLinkRetryOptions> configure)
    {
        Configure(() =>
        {
            ArgumentNullException.ThrowIfNull(configure);
            configure(_retry);
            _retryConfigured = true;
            _retryPolicy = null;
        });
        return this;
    }

    /// <summary>Enables a custom retry policy for explicitly idempotent unary calls.</summary>
    public SharpLinkClientBuilder UseRetry(ISharpLinkRetryPolicy policy)
    {
        Configure(() =>
        {
            ArgumentNullException.ThrowIfNull(policy);
            _retryPolicy = policy;
            _retryConfigured = true;
        });
        return this;
    }

    /// <summary>Uses a synchronous custom endpoint admission policy for cluster attempts.</summary>
    public SharpLinkClientBuilder UseEndpointAdmission(ISharpLinkEndpointAdmissionPolicy policy)
    {
        Configure(() =>
        {
            ArgumentNullException.ThrowIfNull(policy);
            if (_circuitBreakerConfigured)
                throw new InvalidOperationException("UseEndpointAdmission and UseCircuitBreaker are mutually exclusive.");
            _endpointAdmissionPolicy = policy;
        });
        return this;
    }

    /// <summary>Enables the built-in endpoint-generation circuit breaker for cluster attempts.</summary>
    public SharpLinkClientBuilder UseCircuitBreaker(Action<SharpLinkCircuitBreakerOptions> configure)
    {
        Configure(() =>
        {
            ArgumentNullException.ThrowIfNull(configure);
            if (_endpointAdmissionPolicy is not null)
                throw new InvalidOperationException("UseEndpointAdmission and UseCircuitBreaker are mutually exclusive.");
            configure(_circuitBreaker);
            _circuitBreakerConfigured = true;
        });
        return this;
    }

    /// <summary>Configures one explicit reconnect timing policy for every endpoint mode.</summary>
    public SharpLinkClientBuilder UseReconnectPolicy(SharpLinkReconnectPolicy policy)
    {
        Configure(() => _reconnectPolicy = policy ?? throw new ArgumentNullException(nameof(policy)));
        return this;
    }

    /// <summary>
    /// Sets the reconnect-jitter strategy for deterministic internal lifecycle tests. Production
    /// callers use the process-safe random strategy selected by the Builder default.
    /// </summary>
    internal SharpLinkClientBuilder UseReconnectJitterForTesting(ISharpLinkReconnectJitter reconnectJitter)
    {
        Configure(() => _reconnectJitter = reconnectJitter ?? throw new ArgumentNullException(nameof(reconnectJitter)));
        return this;
    }

    /// <summary>Builds a normal client using one complete generated-manifest snapshot.</summary>
    public ISharpLinkClient Build()
        => Materialize(CompileForBuild());

    // Multi-cluster callers compile once, use this exact plan for budget validation, then materialize it.
    internal ClientBuildPlan CompileForMultiCluster(
        IReadOnlyList<ISharpLinkGeneratedAssemblyManifest> staticManifests)
        => CompileForBuild(new FixedGeneratedManifestSource(staticManifests));

    internal ISharpLinkClient MaterializeCompiledPlan(ClientBuildPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        return Materialize(plan);
    }

    internal void DiscardCompiledPlan(ClientBuildPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        plan.MarkDiscarded();
        DisposeUnbuiltResources();
    }

    internal void DisposeUnbuiltResources()
    {
        ClientRuntimeResources? resources;
        lock (_configurationGate)
        {
            if (_state == BuilderState.Consumed)
                return;

            resources = _pendingResources ?? CreateRuntimeResources(_topology);
            _pendingResources = resources;
            _topology = null;
            _state = BuilderState.Consumed;
        }

        resources.DisposeUnmaterialized();
    }

    private ClientBuildPlan CompileForBuild()
        => CompileForBuildCore(_runtimeContextBuilder.Compile);

    private ClientBuildPlan CompileForBuild(IGeneratedManifestSource manifestSource)
    {
        ArgumentNullException.ThrowIfNull(manifestSource);
        return CompileForBuildCore(() => _runtimeContextBuilder.Compile(manifestSource));
    }

    private ClientBuildPlan CompileForBuildCore(
        Func<SharpLinkRuntimeContextBuildPlan> compileRuntimeContext)
    {
        ArgumentNullException.ThrowIfNull(compileRuntimeContext);
        BeginBuild();
        try
        {
            var plan = CompilePlan(compileRuntimeContext);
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

    private ClientBuildPlan CompilePlan(
        Func<SharpLinkRuntimeContextBuildPlan> compileRuntimeContext)
    {
        var requestTimeoutPolicy = _requestTimeoutPolicy;
        if (!requestTimeoutPolicy.IsSpecified)
        {
            throw new InvalidOperationException(
                "A request-timeout policy must be selected before building the client. " +
                "Call UseRequestTimeout() for the recommended 30-second fallback, " +
                "UseRequestTimeout(timeout) for a custom fallback, or DisableRequestTimeout() to explicitly allow no client-wide fallback.");
        }

        var draft = _topology ?? throw new InvalidOperationException(
            "Transport, endpoint(s), or an endpoint resolver must be set before building the client.");
        var runtimeContext = compileRuntimeContext();
        var resources = CreateRuntimeResources(draft);
        var topology = CompileTopology(draft, runtimeContext, out var connectionPool, out var cluster);
        var retry = CreateRetryPlan();
        var circuitBreaker = CreateCircuitBreakerPlan();
        var reconnectPolicy = _reconnectPolicy ?? CreateLegacyReconnectPolicy(topology);

        return new ClientBuildPlan(
            topology,
            resources,
            runtimeContext,
            _requestCompressionPolicy,
            _beforeReadyPublicationTestHook,
            _heartbeatInterval,
            _heartbeatTimeout,
            requestTimeoutPolicy.TimeoutOrNull,
            requestTimeoutPolicy.Source,
            _rpcSessionFlushOptions,
            connectionPool,
            cluster,
            _loadBalancingStrategy,
            _endpointSelector,
            retry,
            _retryPolicy,
            circuitBreaker,
            _endpointAdmissionPolicy,
            _authenticator,
            _loggerFactory ?? NullLoggerFactory.Instance,
            [.. _interceptors],
            reconnectPolicy,
            _reconnectJitter)
        { UnaryInterceptors = [.. _unaryInterceptors] };
    }

    private static SharpLinkReconnectPolicy CreateLegacyReconnectPolicy(ClientTopologyPlan topology)
    {
        var cluster = topology is DynamicResolverTopologyPlan or
            StaticEndpointsTopologyPlan { EndpointCount: > 1 };
        return cluster
            ? new SharpLinkReconnectPolicy(
                TimeSpan.FromMilliseconds(100),
                TimeSpan.FromSeconds(5),
                2d,
                1d,
                1.25d,
                TimeSpan.Zero)
            : new SharpLinkReconnectPolicy(
                TimeSpan.FromMilliseconds(100),
                TimeSpan.FromSeconds(5),
                2d,
                0.8d,
                1.2d,
                TimeSpan.FromSeconds(30));
    }

    private ClientTopologyPlan CompileTopology(
        ClientTopologyDraft draft,
        SharpLinkRuntimeContextBuildPlan runtimeContext,
        out ClientConnectionPoolPlan connectionPool,
        out ClientClusterPlan? cluster)
    {
        switch (draft)
        {
            case FixedTransportTopologyDraft:
                connectionPool = CreateConnectionPoolPlan(runtimeContext);
                cluster = null;
                return new FixedTransportTopologyPlan();

            case StaticEndpointsTopologyDraft staticDraft:
                {
                    var endpoints = CreateEndpointSnapshot(staticDraft.Endpoints, allowEmpty: false);
                    if (endpoints.Length == 1)
                    {
                        if (_clusterConfigured)
                            throw new InvalidOperationException("UseCluster requires two or more endpoints.");
                        connectionPool = CreateConnectionPoolPlan(runtimeContext);
                        cluster = null;
                    }
                    else
                    {
                        if (_connectionPoolConfigured)
                            throw new InvalidOperationException("UseConnectionPool is only available for a fixed single endpoint.");
                        connectionPool = default;
                        cluster = CreateClusterPlan(_cluster.CloneValidated(endpoints.Length));
                    }
                    return new StaticEndpointsTopologyPlan(endpoints, staticDraft.TransportFactory);
                }

            case DynamicResolverTopologyDraft dynamicDraft:
                if (_connectionPoolConfigured)
                    throw new InvalidOperationException("UseConnectionPool is only available for a fixed single endpoint.");
                connectionPool = default;
                cluster = CreateClusterPlan(_cluster.CloneValidatedForDynamicResolver());
                return new DynamicResolverTopologyPlan(dynamicDraft.TransportFactory);

            default:
                throw new UnreachableException();
        }
    }

    private ISharpLinkClient Materialize(ClientBuildPlan plan)
    {
        try
        {
            return ClientRuntimeMaterializer.Materialize(plan);
        }
        finally
        {
            CompleteBuild();
        }
    }

    // Dynamic clusters materialize endpoint factories after Build has committed. Their local runtime cleanup
    // remains separate from the construction transaction and must not be used by builder materialization.
    internal static IClientTransportFactory CreateRuntimeTransportFactory(
        SharpLinkEndpoint endpoint,
        SharpLinkEndpointTransportFactory factory,
        SharpLinkRuntimeContext runtimeContext)
    {
        var transport = factory(endpoint) ?? throw new InvalidOperationException("Endpoint transport factory returned null.");
        if (transport is IPerformanceProfileAwareTransport profileAware)
        {
            try
            {
                profileAware.BindPerformanceProfile(runtimeContext.PerformanceProfile);
            }
            catch (Exception bindingException)
            {
                try
                {
                    SharpLinkAsyncCleanup.DisposeSynchronously(transport);
                }
                catch (Exception cleanupException)
                {
                    throw new AggregateException(bindingException, cleanupException);
                }
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(bindingException).Throw();
                throw new UnreachableException();
            }
        }
        return transport;
    }

    internal static SharpLinkEndpoint[] CreateEndpointSnapshot(
        IEnumerable<SharpLinkEndpoint> source,
        bool allowEmpty)
    {
        var endpoints = new List<SharpLinkEndpoint>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var endpoint in source)
        {
            ArgumentNullException.ThrowIfNull(endpoint);
            ArgumentException.ThrowIfNullOrWhiteSpace(endpoint.Id);
            if (endpoint.Id.Length > 256 || !StringComparer.Ordinal.Equals(endpoint.Id, endpoint.Id.Trim()))
                throw new ArgumentException("Endpoint IDs must be trimmed and at most 256 characters.", nameof(source));
            ArgumentNullException.ThrowIfNull(endpoint.Address);
            if (endpoint.Attributes is null)
                throw new ArgumentException("Endpoint attributes cannot be null.", nameof(source));
            if (endpoint.Attributes.Count > 32)
                throw new ArgumentException("An endpoint supports at most 32 attributes.", nameof(source));
            var attributes = new Dictionary<string, string>(endpoint.Attributes.Count, StringComparer.Ordinal);
            foreach (var attribute in endpoint.Attributes)
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(attribute.Key);
                ArgumentNullException.ThrowIfNull(attribute.Value);
                if (attribute.Key.Length > 128 || attribute.Value.Length > 1024)
                    throw new ArgumentException("Endpoint attribute limits were exceeded.", nameof(source));
                attributes.Add(attribute.Key, attribute.Value);
            }
            if (!ids.Add(endpoint.Id))
                throw new ArgumentException("Endpoint IDs must be unique.", nameof(source));
            endpoints.Add(new SharpLinkEndpoint
            {
                Id = endpoint.Id,
                Address = endpoint.Address,
                Authority = endpoint.Authority,
                Attributes = attributes.ToFrozenDictionary(StringComparer.Ordinal)
            });
            if (endpoints.Count > SharpLinkClusterOptions.MaximumEndpoints)
                throw new ArgumentException("A static topology supports at most 64 endpoints.", nameof(source));
        }
        if (!allowEmpty && endpoints.Count == 0)
            throw new ArgumentException("At least one endpoint is required.", nameof(source));
        return [.. endpoints];
    }

    private ClientConnectionPoolPlan CreateConnectionPoolPlan(SharpLinkRuntimeContextBuildPlan runtimeContext)
    {
        var snapshot = _connectionPoolConfigured
            ? _connectionPool.CloneValidated()
            : new SharpLinkConnectionPoolOptions
            {
                MinConnections = 1,
                MaxConnections = Math.Max(
                    1,
                    runtimeContext.PerformanceProfile == SharpLinkPerformanceProfile.Throughput
                        ? Math.Min(Environment.ProcessorCount, 4)
                        : 1)
            }.CloneValidated();
        return new ClientConnectionPoolPlan(snapshot.MinConnections, snapshot.MaxConnections);
    }

    private ClientRetryPlan? CreateRetryPlan()
    {
        if (!_retryConfigured)
            return null;
        var snapshot = _retry.CloneValidated();
        return new ClientRetryPlan(
            snapshot.MaxAttempts,
            snapshot.InitialBackoff,
            snapshot.MaxBackoff,
            snapshot.JitterRatio);
    }

    private ClientCircuitBreakerPlan? CreateCircuitBreakerPlan()
    {
        if (!_circuitBreakerConfigured)
            return null;
        var snapshot = _circuitBreaker.CloneValidated();
        return new ClientCircuitBreakerPlan(
            snapshot.MinimumThroughput,
            snapshot.FailureRatio,
            snapshot.SamplingDuration,
            snapshot.BreakDuration,
            snapshot.HalfOpenMaxCalls);
    }

    private static ClientClusterPlan CreateClusterPlan(SharpLinkClusterOptions snapshot)
        => new(
            snapshot.MaxEndpoints,
            snapshot.MinReadyEndpoints,
            snapshot.MaxConnections,
            snapshot.MaxConnectionsPerEndpoint,
            snapshot.MaxRetiringConnections);

    private static ClientRuntimeResources CreateRuntimeResources(ClientTopologyDraft? topology)
        => topology switch
        {
            FixedTransportTopologyDraft fixedTransport => new ClientRuntimeResources(fixedTransport.Transport, null),
            DynamicResolverTopologyDraft dynamicResolver => new ClientRuntimeResources(null, dynamicResolver.Resolver),
            _ => new ClientRuntimeResources(null, null)
        };

    private void SetTopology(ClientTopologyDraft topology)
    {
        EnsureTopologyAvailable(topology.Kind);
        _topology = topology;
    }

    private void EnsureTopologyAvailable(ClientTopologyKind kind)
    {
        if (_topology is null)
            return;

        if (_topology.Kind != kind)
        {
            throw new InvalidOperationException(
                "UseTransport, UseEndpoint(s), and UseEndpointResolver are mutually exclusive.");
        }

        throw new InvalidOperationException("A Client topology has already been configured for this builder.");
    }

    private void Configure(Action configure)
    {
        lock (_configurationGate)
        {
            EnsureMutable();
            configure();
        }
    }

    private void BeginBuild()
    {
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
            _topology = null;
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
