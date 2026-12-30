namespace SharpLink.Client;

/// <summary>Configures and creates an independently owned SharpLink RPC client.</summary>
public sealed partial class SharpLinkClientBuilder : IDisposable
{
    private const string ConsumedBuilderMessage = "This SharpLink builder has already been consumed.";
    private static readonly TimeSpan RecommendedRequestTimeout = TimeSpan.FromSeconds(30);

    private readonly object _configurationGate = new();
    private readonly SharpLinkRuntimeContextBuilder _runtimeContextBuilder = new();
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

    private SharpLinkClientBuilder() { }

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

    /// <summary>Adds an around interceptor to generated calls on the built Client.</summary>
    public SharpLinkClientBuilder AddInterceptor(ISharpLinkInterceptor interceptor)
    {
        ArgumentNullException.ThrowIfNull(interceptor);
        Configure(() => _unaryInterceptors.Add(new(interceptor)));
        return this;
    }

    /// <summary>Adds a global or exact-type typed interceptor in registration order.</summary>
    public SharpLinkClientBuilder AddInterceptor(SharpLinkInterceptorRegistration registration)
    {
        ArgumentNullException.ThrowIfNull(registration);
        Configure(() => _unaryInterceptors.Add(registration.Stage));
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

    /// <summary>Abandons this builder and releases its configured transport or resolver before a build starts.</summary>
    /// <remarks>Repeated calls and calls during or after a build have no effect. Dispose the built client separately.</remarks>
    /// <exception cref="InvalidOperationException">Called inside this builder's configuration callback.</exception>
    public void Dispose()
    {
        EnsureOutsideConfiguration();
        DisposeUnbuiltResources(onlyIfMutable: true);
    }

    internal void DisposeUnbuiltResources() => DisposeUnbuiltResources(onlyIfMutable: false);

    private void DisposeUnbuiltResources(bool onlyIfMutable)
    {
        ClientRuntimeResources? resources;
        lock (_configurationGate)
        {
            if (_state == BuilderState.Consumed || (onlyIfMutable && _state != BuilderState.Mutable))
                return;

            resources = _pendingResources ?? CreateRuntimeResources(_topology);
            _pendingResources = null;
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
            reconnectPolicy,
            _reconnectJitter)
        {
            UnaryInterceptors = [.. _unaryInterceptors],
            ImplicitContractBindingDisabled = _implicitContractBindingDisabled,
            DeclaredContracts = [.. _declaredContracts]
        };
    }

    private ISharpLinkClient Materialize(ClientBuildPlan plan)
    {
        try
        {
            var client = ClientRuntimeMaterializer.Materialize(plan);
            if (_peerHost is not null)
            {
                var dialer = (SharpLinkClient)client;
                dialer.PeerHostPlan = new(_peerHost, plan.CreateStaticManifestSnapshot(), plan.LoggerFactory);
                dialer.PeerDeadlines = _peerHost.Deadlines;
                dialer.TelemetryTransportRole = PeerTransportRole.Dialer;
            }
            return client;
        }
        finally
        {
            CompleteBuild();
        }
    }

    private static ClientRuntimeResources CreateRuntimeResources(ClientTopologyDraft? topology)
        => topology switch
        {
            FixedTransportTopologyDraft fixedTransport => new ClientRuntimeResources(fixedTransport.Transport, null),
            DynamicResolverTopologyDraft dynamicResolver => new ClientRuntimeResources(null, dynamicResolver.Resolver),
            _ => new ClientRuntimeResources(null, null)
        };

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
