using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;

namespace SharpLink.Client;

/// <summary>Builds a coordinator that routes generated contracts to isolated child clients.</summary>
public sealed class SharpLinkMultiClusterClientBuilder : IDisposable
{
    private enum BuilderState { Mutable, Validating, Consumed }

    private readonly Lock _childGate = new();
    private BuilderState _state;
    private SharpLinkMultiClusterOptions _options = new();
    private readonly Dictionary<SharpLinkClusterKey, ClusterConfiguration> _clusters = [];
    private IGeneratedManifestSource _manifestSource = GlobalCatalogManifestSource.Instance;
    private IGeneratedClusterRouteSource _routeSource = GlobalCatalogClusterRouteSource.Instance;
    private ILoggerFactory? _loggerFactory;
    private ClientRequestTimeoutPolicy _requestTimeoutPolicy = ClientRequestTimeoutPolicy.Unspecified;

    private SharpLinkMultiClusterClientBuilder() { }

    /// <summary>Creates a multi-cluster client builder.</summary>
    public static SharpLinkMultiClusterClientBuilder Create() => new();

    /// <summary>Configures a copy of the global limits. The limits are validated at Build.</summary>
    /// <exception cref="InvalidOperationException">
    /// The builder is building or consumed, or another Configure call published limits during the callback.
    /// </exception>
    public SharpLinkMultiClusterClientBuilder Configure(Action<SharpLinkMultiClusterOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        SharpLinkMultiClusterOptions original;
        lock (_childGate)
        {
            EnsureMutable();
            original = _options;
        }

        // Run application code outside the gate. Neither the original nor the published copy escapes.
        var draft = original.Clone();
        configure(draft);
        lock (_childGate)
        {
            EnsureMutable();
            if (!ReferenceEquals(original, _options))
                throw new InvalidOperationException("Another Configure call changed the multi-cluster limits.");
            _options = draft.Clone();
        }
        return this;
    }

    /// <summary>Uses the recommended 30-second request-timeout fallback for child clients unless a slot overrides it.</summary>
    public SharpLinkMultiClusterClientBuilder UseRequestTimeout()
        => SetRequestTimeoutPolicy(ClientRequestTimeoutPolicy.Recommended(TimeSpan.FromSeconds(30)));

    /// <summary>Uses a custom request-timeout fallback for child clients unless a slot overrides it.</summary>
    public SharpLinkMultiClusterClientBuilder UseRequestTimeout(TimeSpan timeout)
        => SetRequestTimeoutPolicy(ClientRequestTimeoutPolicy.Custom(timeout));

    /// <summary>Explicitly disables the client-wide request-timeout fallback for child clients unless a slot overrides it.</summary>
    public SharpLinkMultiClusterClientBuilder DisableRequestTimeout()
        => SetRequestTimeoutPolicy(ClientRequestTimeoutPolicy.Disabled);

    private SharpLinkMultiClusterClientBuilder SetRequestTimeoutPolicy(ClientRequestTimeoutPolicy policy)
    {
        lock (_childGate)
        {
            EnsureMutable();
            _requestTimeoutPolicy = policy;
        }
        return this;
    }

    /// <summary>
    /// Uses instance-scoped bootstrap sources for coordinator Compile. Each source is queried once;
    /// each compiled child retains only the filtered immutable manifest closure that it owns.
    /// </summary>
    internal SharpLinkMultiClusterClientBuilder UseGeneratedDiscoverySources(
        IGeneratedManifestSource manifestSource,
        IGeneratedClusterRouteSource routeSource)
    {
        ArgumentNullException.ThrowIfNull(manifestSource);
        ArgumentNullException.ThrowIfNull(routeSource);
        lock (_childGate)
        {
            EnsureMutable();
            _manifestSource = manifestSource;
            _routeSource = routeSource;
        }
        return this;
    }

    /// <summary>Adds a cluster slot. By default it must have at least one static contract route.</summary>
    public SharpLinkMultiClusterClientBuilder AddCluster(
        SharpLinkClusterKey cluster,
        Action<SharpLinkClientBuilder> configure,
        Action<SharpLinkMultiClusterSlotOptions>? configureSlot = null)
    {
        ValidateCluster(cluster);
        ArgumentNullException.ThrowIfNull(configure);
        lock (_childGate)
        {
            EnsureMutable();
            if (_clusters.ContainsKey(cluster))
                throw new InvalidOperationException($"Cluster '{cluster}' has already been configured.");
        }

        var slotOptions = new SharpLinkMultiClusterSlotOptions();
        configureSlot?.Invoke(slotOptions);
        var child = SharpLinkClientBuilder.Create();
        try
        {
            configure(child);
            lock (_childGate)
            {
                EnsureMutable();
                _clusters.Add(cluster, new ClusterConfiguration(cluster, child, slotOptions.AllowDynamicContracts));
            }
            return this;
        }
        catch (Exception failure)
        {
            try { child.Dispose(); }
            catch (Exception cleanup) { throw new AggregateException(failure, cleanup); }
            throw;
        }
    }

    private void EnsureMutable()
    {
        if (_state != BuilderState.Mutable)
            throw new InvalidOperationException("This SharpLink builder is building or has already been consumed.");
    }

    /// <summary>Builds the coordinator without opening network connections.</summary>
    public ISharpLinkMultiClusterClient Build()
    {
        lock (_childGate)
        {
            EnsureMutable();
            _state = BuilderState.Validating;
        }
        try { return BuildCore(); }
        finally
        {
            // Discovery and policy validation can be retried until the first child is claimed.
            lock (_childGate)
            {
                if (_state == BuilderState.Validating)
                    _state = BuilderState.Mutable;
            }
        }
    }

    private ISharpLinkMultiClusterClient BuildCore()
    {
        var options = _options.CloneValidated();
        if (!_requestTimeoutPolicy.IsSpecified)
        {
            throw new InvalidOperationException(
                "A request-timeout policy must be selected before building the multi-cluster client. " +
                "Call UseRequestTimeout() for the recommended 30-second fallback, " +
                "UseRequestTimeout(timeout) for a custom fallback, or DisableRequestTimeout() to explicitly allow no client-wide fallback.");
        }
        if (_clusters.Count == 0)
            throw new InvalidOperationException("At least one cluster slot must be configured.");
        if (_clusters.Count > options.MaxClusters)
            throw new InvalidOperationException($"Configured cluster count exceeds MaxClusters ({options.MaxClusters}).");

        var configuredRoutes = GeneratedClusterRouteSnapshot.Capture(_routeSource).Routes
            .Where(route => _clusters.ContainsKey(route.Cluster))
            .ToArray();
        InitializeRoutedAssemblyModules(configuredRoutes);
        var manifestSnapshot = GeneratedManifestSnapshot.Capture(_manifestSource);
        var routedAssemblies = new HashSet<Assembly>(ReferenceEqualityComparer.Instance);
        foreach (var route in configuredRoutes)
            routedAssemblies.Add(route.ContractAssembly);
        var manifestByAssembly = LoadRoutedManifestGraph(routedAssemblies, manifestSnapshot);

        var manifestsByCluster = _clusters.Keys.ToDictionary(
            static key => key,
            static _ => new Dictionary<Assembly, ISharpLinkGeneratedAssemblyManifest>(ReferenceEqualityComparer.Instance));
        var assemblyOwners = new Dictionary<Assembly, SharpLinkClusterKey>(ReferenceEqualityComparer.Instance);
        foreach (var route in configuredRoutes)
        {
            if (!manifestByAssembly.TryGetValue(route.ContractAssembly, out var contractManifest))
            {
                throw new InvalidOperationException(
                    $"Static route '{route.ContractAssemblyIdentity}' does not reference a compatible generated contract manifest.");
            }
            if (contractManifest.Contracts.Count == 0)
            {
                throw new InvalidOperationException(
                    $"Static route '{route.ContractAssemblyIdentity}' must reference an assembly that owns at least one generated contract.");
            }
            if (assemblyOwners.TryGetValue(route.ContractAssembly, out var existingCluster))
            {
                if (existingCluster != route.Cluster)
                {
                    throw new InvalidOperationException(
                        $"Contract assembly '{route.ContractAssemblyIdentity}' is routed to both '{existingCluster}' and '{route.Cluster}'.");
                }
                continue;
            }

            assemblyOwners.Add(route.ContractAssembly, route.Cluster);
            AddManifestClosure(contractManifest, route.Cluster, manifestsByCluster, manifestByAssembly, includeContractPolicyDependencies: true);
        }

        foreach (var configuration in _clusters.Values)
        {
            if (manifestsByCluster[configuration.Key].Values.All(static manifest => manifest.Contracts.Count == 0) &&
                !configuration.AllowDynamicContracts)
            {
                throw new InvalidOperationException(
                    $"Cluster '{configuration.Key}' has no static contract route. Configure AllowDynamicContracts to create a dynamic-only slot.");
            }
        }

        var compiledPlans = new List<CompiledClusterPlan>(_clusters.Count);
        var configuredConnections = 0;
        try
        {
            foreach (var configuration in _clusters.Values)
            {
                var staticManifests = manifestsByCluster[configuration.Key].Values
                    .OrderBy(static manifest => manifest.OwnerAssembly.FullName, StringComparer.Ordinal)
                    .Select(manifest => IsRoutedToCluster(manifest, configuration.Key, assemblyOwners)
                        ? manifest
                        : new DependencyManifestView(manifest))
                    .ToArray();
                if (compiledPlans.Count == 0)
                {
                    lock (_childGate)
                        _state = BuilderState.Consumed;
                }

                // Bind logger precedence at Build: explicit child > coordinator > Host.
                // This also covers child slots added before or after UseLoggerFactory.
                if (_loggerFactory is not null)
                    configuration.Builder.UseLoggerFactoryIfUnset(_loggerFactory);
                configuration.Builder.ApplyRequestTimeoutPolicyIfUnspecified(_requestTimeoutPolicy);
                var plan = configuration.Builder.CompileForMultiCluster(staticManifests);
                compiledPlans.Add(new CompiledClusterPlan(
                    configuration,
                    plan,
                    plan.RuntimeContext.GeneratedManifests));
                configuredConnections = checked(configuredConnections + plan.MaximumConnections);
            }
        }
        catch (Exception buildException) when (_state == BuilderState.Consumed)
        {
            RethrowAfterDiscardingCompiledPlans(buildException, compiledPlans);
        }
        if (configuredConnections > options.MaxTotalConfiguredConnections)
        {
            var budgetFailure = new InvalidOperationException(
                $"Configured child connection budget ({configuredConnections}) exceeds MaxTotalConfiguredConnections ({options.MaxTotalConfiguredConnections}).");
            RethrowAfterDiscardingCompiledPlans(budgetFailure, compiledPlans);
        }

        var createdSlots = new List<SharpLinkClusterSlot>(_clusters.Count);
        using var transaction = new SynchronousBuildTransaction();
        try
        {
            foreach (var compiled in compiledPlans)
            {
                compiled.MaterializationStarted = true;
                var child = transaction.Own(
                    compiled.Configuration.Builder.MaterializeCompiledPlan(compiled.Plan),
                    static client => SharpLinkAsyncCleanup.DisposeSynchronously(client),
                    SynchronousBuildResourceMetadata.FrameworkOwned(
                        $"Multi-cluster child '{compiled.Configuration.Key}'"));
                createdSlots.Add(new SharpLinkClusterSlot(
                    compiled.Configuration.Key,
                    child,
                    compiled.Configuration.AllowDynamicContracts,
                    compiled.Plan.MaximumConnections,
                    compiled.StaticManifests));
            }

            var slots = createdSlots.ToFrozenDictionary(static slot => slot.Key);
            var routes = BuildStaticRoutes(slots, assemblyOwners, manifestByAssembly);
            var client = new SharpLinkMultiClusterClient(
                options,
                slots,
                routes,
                [],
                configuredConnections,
                _loggerFactory,
                _requestTimeoutPolicy);
            transaction.Commit();
            return client;
        }
        catch (Exception buildException)
        {
            RethrowAfterDiscardingCompiledPlans(buildException, compiledPlans, transaction);
            throw new UnreachableException();
        }
    }

    /// <summary>Configures an application-owned coordinator logger. Unconfigured children inherit it at Build.</summary>
    public SharpLinkMultiClusterClientBuilder UseLoggerFactory(ILoggerFactory loggerFactory)
    {
        ArgumentNullException.ThrowIfNull(loggerFactory);
        lock (_childGate)
        {
            EnsureMutable();
            _loggerFactory = loggerFactory;
        }
        return this;
    }

    /// <summary>Uses the Host logger only if no coordinator logger was configured.</summary>
    internal void UseLoggerFactoryIfUnset(ILoggerFactory loggerFactory)
    {
        ArgumentNullException.ThrowIfNull(loggerFactory);
        lock (_childGate)
        {
            EnsureMutable();
            _loggerFactory ??= loggerFactory;
        }
    }



    internal static SharpLinkPreparedCluster PrepareRuntimeCluster(
        SharpLinkClusterKey cluster,
        SharpLinkClientBuilder builder,
        bool allowDynamicContracts,
        IGeneratedManifestSource manifestSource,
        IGeneratedClusterRouteSource routeSource)
    {
        ValidateCluster(cluster);
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(manifestSource);
        ArgumentNullException.ThrowIfNull(routeSource);

        var configuredRoutes = GeneratedClusterRouteSnapshot.Capture(routeSource).Routes
            .Where(route => route.Cluster == cluster)
            .ToArray();
        InitializeRoutedAssemblyModules(configuredRoutes);
        var manifestSnapshot = GeneratedManifestSnapshot.Capture(manifestSource);
        var routedAssemblies = new HashSet<Assembly>(ReferenceEqualityComparer.Instance);
        foreach (var route in configuredRoutes)
            routedAssemblies.Add(route.ContractAssembly);
        var manifestsByAssembly = LoadRoutedManifestGraph(routedAssemblies, manifestSnapshot);
        var manifestsByCluster = new Dictionary<SharpLinkClusterKey, Dictionary<Assembly, ISharpLinkGeneratedAssemblyManifest>>
        {
            [cluster] = new(ReferenceEqualityComparer.Instance)
        };
        var assemblyOwners = new Dictionary<Assembly, SharpLinkClusterKey>(ReferenceEqualityComparer.Instance);
        foreach (var route in configuredRoutes)
        {
            if (!manifestsByAssembly.TryGetValue(route.ContractAssembly, out var contractManifest))
            {
                throw new InvalidOperationException(
                    $"Static route '{route.ContractAssemblyIdentity}' does not reference a compatible generated contract manifest.");
            }
            if (contractManifest.Contracts.Count == 0)
            {
                throw new InvalidOperationException(
                    $"Static route '{route.ContractAssemblyIdentity}' must reference an assembly that owns at least one generated contract.");
            }
            if (!assemblyOwners.TryAdd(route.ContractAssembly, cluster))
                continue;
            AddManifestClosure(contractManifest, route.Cluster, manifestsByCluster, manifestsByAssembly, includeContractPolicyDependencies: true);
        }

        if (manifestsByCluster[cluster].Values.All(static manifest => manifest.Contracts.Count == 0) &&
            !allowDynamicContracts)
        {
            throw new InvalidOperationException(
                $"Cluster '{cluster}' has no static contract route. Configure AllowDynamicContracts to create a dynamic-only slot.");
        }

        var staticManifests = manifestsByCluster[cluster].Values
            .OrderBy(static manifest => manifest.OwnerAssembly.FullName, StringComparer.Ordinal)
            .Select(manifest => IsRoutedToCluster(manifest, cluster, assemblyOwners)
                ? manifest
                : new DependencyManifestView(manifest))
            .ToArray();
        var plan = builder.CompileForMultiCluster(staticManifests);
        var connectionBudget = plan.MaximumConnections;
        using var transaction = new SynchronousBuildTransaction();
        try
        {
            var child = transaction.Own(
                builder.MaterializeCompiledPlan(plan),
                static client => SharpLinkAsyncCleanup.DisposeSynchronously(client),
                SynchronousBuildResourceMetadata.FrameworkOwned(
                    $"Runtime multi-cluster child '{cluster}'"));
            var slot = new SharpLinkClusterSlot(
                cluster,
                child,
                allowDynamicContracts,
                connectionBudget,
                plan.RuntimeContext.GeneratedManifests);
            var slots = new Dictionary<SharpLinkClusterKey, SharpLinkClusterSlot> { [cluster] = slot }
                .ToFrozenDictionary();
            var routes = BuildStaticRoutes(slots, assemblyOwners, manifestsByAssembly);
            var prepared = new SharpLinkPreparedCluster(slot, routes);
            transaction.Commit();
            return prepared;
        }
        catch (Exception buildException)
        {
            transaction.Rollback(buildException);
            throw new UnreachableException();
        }
    }

    internal static SharpLinkPreparedCluster PrepareReplacementCluster(
        SharpLinkClusterSlot existingSlot,
        SharpLinkClientBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(existingSlot);
        ArgumentNullException.ThrowIfNull(builder);
        var staticManifests = existingSlot.StaticManifests ?? [];
        var plan = builder.CompileForMultiCluster(staticManifests);
        var connectionBudget = plan.MaximumConnections;
        using var transaction = new SynchronousBuildTransaction();
        try
        {
            var child = transaction.Own(
                builder.MaterializeCompiledPlan(plan),
                static client => SharpLinkAsyncCleanup.DisposeSynchronously(client),
                SynchronousBuildResourceMetadata.FrameworkOwned(
                    $"Replacement multi-cluster child '{existingSlot.Key}'"));
            var slot = new SharpLinkClusterSlot(
                existingSlot.Key,
                child,
                existingSlot.AllowDynamicContracts,
                connectionBudget,
                plan.RuntimeContext.GeneratedManifests);
            var prepared = new SharpLinkPreparedCluster(
                slot,
                FrozenDictionary<Type, SharpLinkClusterRouteRegistration>.Empty);
            transaction.Commit();
            return prepared;
        }
        catch (Exception buildException)
        {
            transaction.Rollback(buildException);
            throw new UnreachableException();
        }
    }

    private static FrozenDictionary<Type, SharpLinkClusterRouteRegistration> BuildStaticRoutes(
        FrozenDictionary<SharpLinkClusterKey, SharpLinkClusterSlot> slots,
        IReadOnlyDictionary<Assembly, SharpLinkClusterKey> assemblyOwners,
        IReadOnlyDictionary<Assembly, ISharpLinkGeneratedAssemblyManifest> manifestsByAssembly)
    {
        var routes = new Dictionary<Type, SharpLinkClusterRouteRegistration>();
        var routesById = new Dictionary<long, SharpLinkClusterRouteRegistration>();
        foreach (var pair in assemblyOwners)
        {
            var slot = slots[pair.Value];
            var manifest = manifestsByAssembly[pair.Key];
            foreach (var contract in manifest.Contracts)
            {
                var registration = new SharpLinkClusterRouteRegistration(
                    contract.ContractType,
                    contract.ContractId,
                    contract.Fingerprint,
                    slot,
                    manifest.OwnerAssembly);
                if (!routes.TryAdd(contract.ContractType, registration) ||
                    !routesById.TryAdd(contract.ContractId, registration))
                {
                    throw new InvalidOperationException(
                        $"Contract '{contract.ContractName}' ({contract.ContractId}) is exposed by more than one multi-cluster slot.");
                }
            }
        }

        return routes.ToFrozenDictionary();
    }

    /// <summary>Abandons this builder and releases the resources of its unbuilt child clients.</summary>
    /// <remarks>
    /// Calls during validation or compilation and repeated calls after ownership transfer have no effect.
    /// After a retryable validation failure, dispose this builder if you abandon the configuration.
    /// </remarks>
    public void Dispose() => DisposeUnbuiltResources();

    internal void DisposeUnbuiltResources()
    {
        lock (_childGate)
        {
            if (_state != BuilderState.Mutable)
                return;
            _state = BuilderState.Consumed;
        }
        if (DisposeUncompiledChildren(0) is not { } failures)
            return;
        if (failures.Count == 1)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failures[0]).Throw();
        throw new AggregateException(failures);
    }

    private List<Exception>? DisposeUncompiledChildren(int compiledCount)
    {
        List<Exception>? failures = null;
        foreach (var configuration in _clusters.Values.Skip(compiledCount).Reverse())
        {
            try { configuration.Builder.Dispose(); }
            catch (Exception cleanup) { (failures ??= []).Add(cleanup); }
        }
        return failures;
    }

    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    private void RethrowAfterDiscardingCompiledPlans(
        Exception primaryException,
        IReadOnlyList<CompiledClusterPlan> compiledPlans,
        SynchronousBuildTransaction? transaction = null)
    {
        ArgumentNullException.ThrowIfNull(primaryException);
        var cleanupFailures = DisposeUncompiledChildren(compiledPlans.Count);
        for (var index = compiledPlans.Count - 1; index >= 0; index--)
        {
            var compiled = compiledPlans[index];
            if (compiled.MaterializationStarted)
                continue;

            try
            {
                compiled.Configuration.Builder.DiscardCompiledPlan(compiled.Plan);
            }
            catch (Exception cleanupException)
            {
                (cleanupFailures ??= []).Add(cleanupException);
            }
        }

        var failure = cleanupFailures is null
            ? primaryException
            : new AggregateException([primaryException, .. cleanupFailures]);
        if (transaction is not null)
        {
            transaction.Rollback(failure);
            throw new UnreachableException();
        }

        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        throw new UnreachableException();
    }

    private static Dictionary<Assembly, ISharpLinkGeneratedAssemblyManifest> LoadRoutedManifestGraph(
        IEnumerable<Assembly> routedAssemblies,
        GeneratedManifestSnapshot manifestSnapshot)
    {
        ArgumentNullException.ThrowIfNull(manifestSnapshot);
        var availableManifests = new Dictionary<Assembly, ISharpLinkGeneratedAssemblyManifest>(
            ReferenceEqualityComparer.Instance);
        foreach (var manifest in manifestSnapshot.Manifests)
            availableManifests.TryAdd(manifest.OwnerAssembly, manifest);

        var manifestsByAssembly = new Dictionary<Assembly, ISharpLinkGeneratedAssemblyManifest>(ReferenceEqualityComparer.Instance);
        var dependenciesExpanded = new HashSet<Assembly>(ReferenceEqualityComparer.Instance);
        var policyExpanded = new HashSet<Assembly>(ReferenceEqualityComparer.Instance);
        var pendingAssemblies = new Queue<(Assembly Assembly, bool IncludeContractPolicyDependencies)>();
        foreach (var routedAssembly in routedAssemblies)
            pendingAssemblies.Enqueue((routedAssembly, true));

        while (pendingAssemblies.TryDequeue(out var pending))
        {
            var assembly = pending.Assembly;
            if (!manifestsByAssembly.TryGetValue(assembly, out var manifest))
            {
                if (!availableManifests.TryGetValue(assembly, out manifest))
                    continue;

                SharpLinkClient.ValidateStaticManifestCompatibility(manifest);
                manifestsByAssembly.Add(assembly, manifest);
            }

            var expandDependencies = dependenciesExpanded.Add(assembly);
            var expandPolicy = pending.IncludeContractPolicyDependencies && policyExpanded.Add(assembly);
            if (!expandDependencies && !expandPolicy)
                continue;

            var seen = new HashSet<string>(StringComparer.Ordinal);
            if (expandDependencies)
            {
                foreach (var dependency in manifest.Dependencies)
                {
                    if (!seen.Add(dependency))
                        continue;
                    var dependencyAssembly = ResolveDependencyAssembly(assembly, dependency);
                    if (dependencyAssembly is not null)
                        pendingAssemblies.Enqueue((dependencyAssembly, false));
                }
            }

            if (!expandPolicy)
                continue;

            foreach (var dependency in manifest.ContractDependencies)
            {
                if (!seen.Add(dependency))
                    continue;
                var dependencyAssembly = ResolveDependencyAssembly(assembly, dependency);
                if (dependencyAssembly is not null)
                    pendingAssemblies.Enqueue((dependencyAssembly, false));
            }
        }

        return manifestsByAssembly;
    }

    private static void InitializeRoutedAssemblyModules(
        IReadOnlyList<SharpLinkGeneratedClusterAssemblyRoute> routes)
    {
        var initialized = new HashSet<Assembly>(ReferenceEqualityComparer.Instance);
        for (var index = 0; index < routes.Count; index++)
        {
            var assembly = routes[index].ContractAssembly;
            if (initialized.Add(assembly))
                RuntimeHelpers.RunModuleConstructor(assembly.ManifestModule.ModuleHandle);
        }
    }

    private static Assembly? ResolveDependencyAssembly(Assembly ownerAssembly, string dependencyIdentity)
    {
        var loadContext = AssemblyLoadContext.GetLoadContext(ownerAssembly) ?? AssemblyLoadContext.Default;
        var loaded = loadContext.Assemblies.FirstOrDefault(assembly =>
            string.Equals(assembly.FullName, dependencyIdentity, StringComparison.Ordinal));
        if (loaded is not null)
            return loaded;

        try
        {
            return loadContext.LoadFromAssemblyName(new AssemblyName(dependencyIdentity));
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not StackOverflowException)
        {
            return null;
        }
    }

    private static void AddManifestClosure(
        ISharpLinkGeneratedAssemblyManifest manifest,
        SharpLinkClusterKey cluster,
        IReadOnlyDictionary<SharpLinkClusterKey, Dictionary<Assembly, ISharpLinkGeneratedAssemblyManifest>> manifestsByCluster,
        IReadOnlyDictionary<Assembly, ISharpLinkGeneratedAssemblyManifest> manifestsByAssembly,
        bool includeContractPolicyDependencies)
    {
        var destination = manifestsByCluster[cluster];
        var newlyAdded = destination.TryAdd(manifest.OwnerAssembly, manifest);
        if (!newlyAdded && !includeContractPolicyDependencies)
            return;

        foreach (var dependencyIdentity in EnumerateDependencyIdentities(manifest, includeContractPolicyDependencies))
        {
            var dependencyAssembly = ResolveDependencyAssembly(manifest.OwnerAssembly, dependencyIdentity);
            if (dependencyAssembly is null || !manifestsByAssembly.TryGetValue(dependencyAssembly, out var dependency))
            {
                throw new InvalidOperationException(
                    $"Static route for '{manifest.OwnerAssembly.FullName}' is missing generated dependency '{dependencyIdentity}' in cluster '{cluster}'.");
            }
            AddManifestClosure(
                dependency,
                cluster,
                manifestsByCluster,
                manifestsByAssembly,
                includeContractPolicyDependencies: false);
        }
    }

    private static IEnumerable<string> EnumerateDependencyIdentities(
        ISharpLinkGeneratedAssemblyManifest manifest,
        bool includeContractPolicyDependencies)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var dependency in manifest.Dependencies)
        {
            if (seen.Add(dependency))
                yield return dependency;
        }

        if (!includeContractPolicyDependencies)
            yield break;

        foreach (var dependency in manifest.ContractDependencies)
        {
            if (seen.Add(dependency))
                yield return dependency;
        }
    }

    private static void ValidateCluster(SharpLinkClusterKey cluster)
    {
        if (!SharpLinkClusterKey.IsValid(cluster.Value))
            throw new ArgumentException("A valid non-default SharpLinkClusterKey is required.", nameof(cluster));
    }

    private static bool IsRoutedToCluster(
        ISharpLinkGeneratedAssemblyManifest manifest,
        SharpLinkClusterKey cluster,
        IReadOnlyDictionary<Assembly, SharpLinkClusterKey> assemblyOwners)
        => assemblyOwners.TryGetValue(manifest.OwnerAssembly, out var owner) && owner == cluster;

    // A dependency can contribute codecs to multiple slots, but proxy descriptors become
    // visible only when its contract-owning assembly is explicitly routed to that slot.
    private sealed class DependencyManifestView(ISharpLinkGeneratedAssemblyManifest source)
        : ISharpLinkGeneratedAssemblyManifest
    {
        public int ApiVersion => source.ApiVersion;
        public int ProtocolVersion => source.ProtocolVersion;
        public string GeneratorVersion => source.GeneratorVersion;
        public Assembly OwnerAssembly => source.OwnerAssembly;
        public RpcHash128 RpcAssemblyHash => source.RpcAssemblyHash;
        public string CompileTimeDescriptor => source.CompileTimeDescriptor;
        public IReadOnlyList<SharpLinkGeneratedContractDescriptor> Contracts => [];
        public IReadOnlyList<SharpLinkGeneratedServiceDescriptor> Services => [];
        public IReadOnlyList<IRpcGeneratedCodecFactory> Codecs => source.Codecs;
        public IReadOnlyList<IRpcGeneratedCodecFactory> ContractCodecs => [];
        public IReadOnlyList<string> Dependencies => source.Dependencies;
        public IReadOnlyList<string> ContractDependencies => [];
    }

    private sealed record ClusterConfiguration(
        SharpLinkClusterKey Key,
        SharpLinkClientBuilder Builder,
        bool AllowDynamicContracts);

    private sealed class CompiledClusterPlan(
        ClusterConfiguration configuration,
        ClientBuildPlan plan,
        IReadOnlyList<ISharpLinkGeneratedAssemblyManifest> staticManifests)
    {
        internal ClusterConfiguration Configuration { get; } = configuration;
        internal ClientBuildPlan Plan { get; } = plan;
        internal IReadOnlyList<ISharpLinkGeneratedAssemblyManifest> StaticManifests { get; } = staticManifests;
        internal bool MaterializationStarted { get; set; }
    }
}

internal sealed record SharpLinkPreparedCluster(
    SharpLinkClusterSlot Slot,
    FrozenDictionary<Type, SharpLinkClusterRouteRegistration> StaticRoutes);
