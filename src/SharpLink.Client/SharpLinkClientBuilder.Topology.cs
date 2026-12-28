namespace SharpLink.Client;

public partial class SharpLinkClientBuilder
{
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
        return new ClientConnectionPoolPlan(
            snapshot.MinConnections, snapshot.MaxConnections, snapshot.MaxConcurrentInitialConnections);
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
}
