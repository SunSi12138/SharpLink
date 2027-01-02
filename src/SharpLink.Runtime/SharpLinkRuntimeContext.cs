using System.Linq;

namespace SharpLink.Runtime;

/// <summary>Immutable, instance-scoped runtime services for one or more SharpLink endpoints.</summary>
public sealed partial class SharpLinkRuntimeContext : IRpcRuntimeContext, IRpcContractCodecProviderResolver, IDisposable
{
    private readonly SharpLinkRuntimeOptions _options;
    private readonly Lock _registrationGate = new();
    private readonly HashSet<RpcGeneratedManifestRegistration> _manifestRegistrations = [];
    private readonly Dictionary<System.Reflection.Assembly, List<ManifestCodecProviderEntry>> _manifestCodecProviders = [];
    // Adoption, publication and starting a module drain invalidate a candidate.
    // Completed unrelated manifest cleanup alone does not.
    private long _publicationRevision;
    private int _disposed;

    internal SharpLinkRuntimeContext(
        SharpLinkRuntimeOptions options,
        RuntimeConcurrencyOptions concurrency,
        BufferWriterPoolOptions bufferPool,
        TimeProvider timeProvider,
        IReadOnlyList<ISharpLinkGeneratedAssemblyManifest> generatedManifests)
    {
        TimeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _options = options.CloneValidated();
        Concurrency = concurrency.CloneValidated();
        Codecs = new RpcCodecProvider(_options.MaxPooledDtoSnapshotBytes);
        var generatedRegistrations = new Dictionary<Type, RpcGeneratedCodecRegistration>();
        var prepared = new List<RpcGeneratedManifestRegistration>(generatedManifests.Count);
        try
        {
            foreach (var manifest in generatedManifests)
            {
                var owner = PrepareGeneratedManifest(manifest, validateReferencedDependencies: false);
                prepared.Add(owner);
                foreach (var pair in owner.Codecs)
                {
                    if (generatedRegistrations.TryGetValue(pair.Key, out var existing) &&
                        !HasSameGeneratedCodecIdentity(existing.Factory, pair.Value.Factory))
                    {
                        throw new InvalidOperationException(
                            $"Generated Codec conflict for '{pair.Key.FullName}': " +
                            $"identity '{DescribeGeneratedCodecIdentity(existing.Factory)}' and " +
                            $"'{DescribeGeneratedCodecIdentity(pair.Value.Factory)}'.");
                    }
                    generatedRegistrations[pair.Key] = pair.Value;
                }
            }
            ValidateReferencedCodecDependencies(prepared, generatedRegistrations);
            PublishGeneratedCodecs(generatedRegistrations);
            foreach (var registration in prepared)
                AdoptGeneratedManifest(registration);
        }
        catch (Exception preparationException)
        {
            ThrowAfterConstructionRollback(preparationException, prepared, (RpcCodecProvider)Codecs);
        }
        Buffers = new SharpLinkBufferWriterPool(bufferPool);
    }

    private static bool HasSameGeneratedCodecIdentity(
        IRpcGeneratedCodecFactory left,
        IRpcGeneratedCodecFactory right)
        => left.CodecHash == right.CodecHash;

    private static string DescribeGeneratedCodecIdentity(IRpcGeneratedCodecFactory factory)
        => $"codec:{factory.CodecHash}";

    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowAfterConstructionRollback(
        Exception preparationException,
        IReadOnlyList<RpcGeneratedManifestRegistration> prepared,
        RpcCodecProvider codecProvider)
    {
        List<Exception>? cleanupFailures = null;
        for (var index = prepared.Count - 1; index >= 0; index--)
        {
            try { prepared[index].Dispose(); }
            catch (Exception cleanupException) { (cleanupFailures ??= []).Add(cleanupException); }
        }
        try { codecProvider.Dispose(); }
        catch (Exception cleanupException) { (cleanupFailures ??= []).Add(cleanupException); }
        if (cleanupFailures is null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(preparationException).Throw();
        cleanupFailures!.Insert(0, preparationException);
        throw new AggregateException(cleanupFailures);
    }

    /// <summary>Gets an isolated copy of the frozen runtime options.</summary>
    public SharpLinkRuntimeOptions Options => _options.CloneValidated();

    /// <inheritdoc />
    public IRpcCodecProvider Codecs { get; }

    /// <summary>Gets the context-owned packet writer pool.</summary>
    public SharpLinkBufferWriterPool Buffers { get; }

    IRpcBufferWriterPool IRpcRuntimeContext.Buffers => Buffers;
    internal RuntimeConcurrencyOptions Concurrency { get; }

    private EndpointVersionServices? _privateVersions;

    internal EndpointVersionServices CreateEndpointVersions()
        => _sharing is null ? PrivateVersions : new(TimeProvider);

    private EndpointVersionServices PrivateVersions
        => _privateVersions ??= new(TimeProvider);

    internal VersionApprovalScheduler VersionApprovals => PrivateVersions.VersionApprovals;

    /// <summary>
    /// Gets the application-owned time source used for monotonic runtime scheduling.
    /// SharpLink never disposes this instance.
    /// </summary>
    public TimeProvider TimeProvider { get; }

    internal SharpLinkProtocolOptions Protocol => _options.Protocol;
    internal SharpLinkFlowControlOptions FlowControl => _options.FlowControl;
    internal SharpLinkCompressionOptions Compression => _options.Compression;
    internal SharpLinkPerformanceProfile PerformanceProfile => _options.PerformanceProfile;

    // A reverse endpoint owns its codecs and pools. Copy the frozen limits only.
    internal void ConfigurePeerRuntime(SharpLinkRuntimeOptions options)
    {
        FlowControl.CopySnapshotTo(options.FlowControl);
        options.MaxPooledDtoSnapshotBytes = _options.MaxPooledDtoSnapshotBytes;
    }

    internal RpcGeneratedManifestRegistration PrepareGeneratedManifest(
        ISharpLinkGeneratedAssemblyManifest manifest)
        => PrepareGeneratedManifest(manifest, validateReferencedDependencies: true);

    private RpcGeneratedManifestRegistration PrepareGeneratedManifest(
        ISharpLinkGeneratedAssemblyManifest manifest,
        bool validateReferencedDependencies)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(manifest);
        SharpLinkGeneratedManifestCompatibility.ThrowIfIncompatible(manifest);
        SharpLinkGeneratedManifestStructureValidator.Validate(manifest);
        var registration = RpcGeneratedManifestRegistration.Create(manifest, Codecs);
        if (!validateReferencedDependencies)
            return registration;
        try
        {
            ValidateReferencedCodecDependencies([registration], CreateGeneratedCodecSnapshot());
            return registration;
        }
        catch
        {
            registration.Dispose();
            throw;
        }
    }

    internal IReadOnlyDictionary<Type, RpcGeneratedCodecRegistration> CreateGeneratedCodecSnapshot()
        => ((RpcCodecProvider)Codecs).CreateGeneratedRegistrationSnapshot();

    internal void PublishGeneratedCodecs(
        IReadOnlyDictionary<Type, RpcGeneratedCodecRegistration> registrations,
        RpcGeneratedManifestRegistration? pendingRegistration = null)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        RpcGeneratedManifestRegistration[] manifests;
        long revision;
        lock (_registrationGate)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            manifests = [.. _manifestRegistrations];
            revision = _publicationRevision;
        }
        // Metadata is application code. It may finish retirement or reenter registration;
        // never hold the context gate while invoking it or trust its original candidate afterward.
        ValidateReferencedCodecDependencies(manifests, registrations);
        if (pendingRegistration is not null)
            ValidateReferencedCodecDependencies([pendingRegistration], registrations);
        lock (_registrationGate)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (revision != _publicationRevision)
                throw new RpcCodecPublicationChangedException();
            foreach (var registration in registrations.Values)
                registration.Owner.ThrowIfPublicationRetired();
            pendingRegistration?.ThrowIfPublicationRetired();
            ((RpcCodecProvider)Codecs).PublishGeneratedRegistrations(registrations);
            _publicationRevision++;
        }
    }

    internal bool TryPublishGeneratedCodecs(
        IReadOnlyDictionary<Type, RpcGeneratedCodecRegistration> registrations,
        RpcGeneratedManifestRegistration? pendingRegistration = null)
    {
        try
        {
            PublishGeneratedCodecs(registrations, pendingRegistration);
            return true;
        }
        catch (RpcCodecPublicationChangedException)
        {
            // Registry owners rebuild through their existing generation/retry loop.
            return false;
        }
    }

    internal void InvalidateGeneratedCodecPublication()
    {
        lock (_registrationGate)
            _publicationRevision++;
    }

    private static void ValidateReferencedCodecDependencies(
        IEnumerable<RpcGeneratedManifestRegistration> manifests,
        IReadOnlyDictionary<Type, RpcGeneratedCodecRegistration> registrations)
    {
        foreach (var registration in manifests)
        {
            if (registration.Manifest is not ISharpLinkReferencedCodecDependencyManifest dependencyManifest)
                continue;
            var dependencies = dependencyManifest.ReferencedCodecDependencies
                ?? throw new InvalidOperationException(
                    $"Generated manifest '{registration.Manifest.OwnerAssembly.FullName}' returned null referenced Codec dependencies.");
            foreach (var dependency in dependencies)
            {
                if (dependency is null)
                {
                    throw new InvalidOperationException(
                        $"Generated manifest '{registration.Manifest.OwnerAssembly.FullName}' contains a null referenced Codec dependency.");
                }
                var targetType = dependency.TargetType ?? throw new InvalidOperationException(
                    $"Generated manifest '{registration.Manifest.OwnerAssembly.FullName}' contains a referenced Codec dependency with no target Type.");
                if (dependency.ExpectedCodecHash.IsEmpty)
                {
                    throw new InvalidOperationException(
                        $"Generated manifest '{registration.Manifest.OwnerAssembly.FullName}' requires referenced generated Codec '{targetType.FullName}' with an empty expected CodecHash.");
                }
                if (!registrations.TryGetValue(targetType, out var actual))
                {
                    throw new InvalidOperationException(
                        $"Generated manifest '{registration.Manifest.OwnerAssembly.FullName}' requires referenced generated Codec '{targetType.FullName}' from the exact bound runtime Type/assembly generation with expected CodecHash '{dependency.ExpectedCodecHash}', but no generated Codec is registered for that exact Type.");
                }
                if (!ReferenceEquals(actual.Owner.Manifest.OwnerAssembly, targetType.Assembly))
                {
                    throw new InvalidOperationException(
                        $"Generated manifest '{registration.Manifest.OwnerAssembly.FullName}' requires referenced generated Codec '{targetType.FullName}' from assembly generation '{targetType.Assembly.FullName}', but the registered Codec is owned by '{actual.Owner.Manifest.OwnerAssembly.FullName}'.");
                }
                if (actual.Factory.CodecHash != dependency.ExpectedCodecHash)
                {
                    throw new InvalidOperationException(
                        $"Generated manifest '{registration.Manifest.OwnerAssembly.FullName}' requires referenced generated Codec '{targetType.FullName}' with expected CodecHash '{dependency.ExpectedCodecHash}', but the exact registered Type has CodecHash '{actual.Factory.CodecHash}'.");
                }
            }
        }
    }

    internal void AdoptGeneratedManifest(RpcGeneratedManifestRegistration registration)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        lock (_registrationGate)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            registration.ThrowIfPublicationRetired();
            if (!_manifestRegistrations.Add(registration))
                return;
            var provider = RpcGeneratedCodecResolver.GetProvider(registration);
            if (!_manifestCodecProviders.TryGetValue(registration.OwnerAssembly, out var providers))
            {
                providers = [];
                _manifestCodecProviders.Add(registration.OwnerAssembly, providers);
            }
            providers.Add(new ManifestCodecProviderEntry(registration, provider));
            _publicationRevision++;
        }
    }

    IRpcCodecProvider IRpcContractCodecProviderResolver.GetContractCodecProvider(System.Reflection.Assembly ownerAssembly)
        => GetManifestCodecProvider(ownerAssembly);

    internal IRpcCodecProvider GetManifestCodecProvider(System.Reflection.Assembly ownerAssembly)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(ownerAssembly);
        lock (_registrationGate)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (_manifestCodecProviders.TryGetValue(ownerAssembly, out var providers) && providers.Count != 0)
                return providers[^1].Provider;
        }

        var loadedGeneratedOwner = SharpLinkGeneratedAssemblyCatalog.CreateSnapshot().Any(manifest =>
            ReferenceEquals(manifest.OwnerAssembly, ownerAssembly));
        if (!loadedGeneratedOwner)
            return Codecs;

        lock (_registrationGate)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (_manifestCodecProviders.TryGetValue(ownerAssembly, out var providers) && providers.Count != 0)
                return providers[^1].Provider;
        }

        throw new InvalidOperationException(
            $"Generated Contract owner '{ownerAssembly.FullName}' has a generated manifest but it was not adopted by this SharpLink runtime context. Rebuild the client/server runtime after loading the Contract assembly.");
    }

    internal RpcGeneratedCodecRegistration? FindGeneratedCodec(ISharpLinkGeneratedAssemblyManifest manifest, Type targetType)
    {
        lock (_registrationGate)
        {
            foreach (var registration in _manifestRegistrations)
            {
                if (ReferenceEquals(registration.Manifest, manifest) &&
                    registration.Codecs.TryGetValue(targetType, out var codec))
                    return codec;
            }
        }
        return null;
    }

    internal void ReleaseGeneratedManifest(RpcGeneratedManifestRegistration registration)
    {
        lock (_registrationGate)
        {
            // Close candidate publication before cleanup can yield or run Adapter callbacks.
            registration.BeginRetirement();
            DetachManifestLocked(registration);
        }
        ((RpcCodecProvider)Codecs).RemoveResolvedCodecs(registration);
        registration.Dispose();
    }

    private void DetachManifestLocked(RpcGeneratedManifestRegistration registration)
    {
        _manifestRegistrations.Remove(registration);
        if (_manifestCodecProviders.TryGetValue(registration.OwnerAssembly, out var providers))
        {
            for (var index = providers.Count - 1; index >= 0; index--)
            {
                if (ReferenceEquals(providers[index].Registration, registration))
                    providers.RemoveAt(index);
            }
            if (providers.Count == 0)
                _manifestCodecProviders.Remove(registration.OwnerAssembly);
        }
    }

    private void DisposeResources()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _privateVersions?.SealVersionObservations();
        RpcGeneratedManifestRegistration[] registrations;
        lock (_registrationGate)
        {
            // A failed endpoint cleanup can leave a reserved or withdrawn generation
            // outside the published set. The final owner must release those scopes too.
            if (_sharing is { } owner)
            {
                foreach (var entry in owner.Dynamic.Values)
                    _manifestRegistrations.Add(entry.Registration);
                owner.Dynamic.Clear();
            }
            registrations = [.. _manifestRegistrations];
            foreach (var registration in registrations)
                registration.BeginRetirement();
            _manifestRegistrations.Clear();
            _manifestCodecProviders.Clear();
        }
        ((RpcCodecProvider)Codecs).Dispose();
        Buffers.Dispose();
        List<Exception>? failures = null;
        for (var index = registrations.Length - 1; index >= 0; index--)
        {
            try { registrations[index].Dispose(); }
            catch (Exception exception) { (failures ??= []).Add(exception); }
        }
        if (failures is { Count: 1 })
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failures[0]).Throw();
        if (failures is not null)
            throw new AggregateException(failures);
    }

    private readonly record struct ManifestCodecProviderEntry(
        RpcGeneratedManifestRegistration Registration,
        IRpcCodecProvider Provider);
}

internal sealed class RpcCodecPublicationChangedException()
    : InvalidOperationException("The generated Codec catalog changed during publication validation.");

/// <summary>Builds and validates an immutable <see cref="SharpLinkRuntimeContext"/>.</summary>
public sealed partial class SharpLinkRuntimeContextBuilder
{
    private readonly SharpLinkRuntimeOptions _options = new();
    private readonly RuntimeConcurrencyOptions _concurrency = new();
    private readonly BufferWriterPoolOptions _bufferPool = new();
    private IGeneratedManifestSource _generatedManifestSource = GlobalCatalogManifestSource.Instance;
    private TimeProvider _timeProvider = TimeProvider.System;

    /// <summary>Configures runtime and protocol limits.</summary>
    public SharpLinkRuntimeContextBuilder Configure(Action<SharpLinkRuntimeOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        ConfigurePrivateRuntime();
        configure(_options);
        return this;
    }

    /// <summary>Configures the context-owned writer pool.</summary>
    public SharpLinkRuntimeContextBuilder ConfigureBufferPool(Action<BufferWriterPoolOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        ConfigurePrivateRuntime();
        configure(_bufferPool);
        return this;
    }

    /// <summary>Configures striped state containers created by this context.</summary>
    public SharpLinkRuntimeContextBuilder ConfigureStateStores(Action<RuntimeConcurrencyOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        ConfigurePrivateRuntime();
        configure(_concurrency);
        return this;
    }

    /// <summary>
    /// Uses an application-owned time source for contexts built by this builder.
    /// The context stores the reference but never disposes it.
    /// </summary>
    public SharpLinkRuntimeContextBuilder UseTimeProvider(TimeProvider timeProvider)
    {
        ConfigurePrivateRuntime();
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        return this;
    }

    /// <summary>
    /// Uses an instance-scoped bootstrap source for subsequent Compile operations. The source is
    /// application-owned and queried exactly once by each Compile; materialized Contexts never retain it.
    /// </summary>
    internal SharpLinkRuntimeContextBuilder UseGeneratedManifestSource(IGeneratedManifestSource source)
    {
        ConfigurePrivateRuntime();
        _generatedManifestSource = source ?? throw new ArgumentNullException(nameof(source));
        return this;
    }

    /// <summary>
    /// Freezes the non-collectible bootstrap manifests. Collectible plugins discovered in
    /// the weak catalog require an explicit module lease on each participating node.
    /// </summary>
    public SharpLinkRuntimeContext Build()
        => _sharedContext == null && ReferenceEquals(_generatedManifestSource, GlobalCatalogManifestSource.Instance)
            ? Build(_generatedManifestSource.CreateSnapshot().Where(item => !item.OwnerAssembly.IsCollectible).ToArray())
            : MaterializeStandalone(Compile());

    internal SharpLinkRuntimeContext Build(bool includeGeneratedAssemblyCatalog)
        => MaterializeStandalone(Compile(includeGeneratedAssemblyCatalog
            ? _generatedManifestSource
            : ReferenceEquals(_generatedManifestSource, GlobalCatalogManifestSource.Instance)
                ? FixedGeneratedManifestSource.Empty
                : _generatedManifestSource));

    internal SharpLinkRuntimeContext Build(IReadOnlyList<ISharpLinkGeneratedAssemblyManifest> generatedManifests)
        => MaterializeStandalone(Compile(new FixedGeneratedManifestSource(generatedManifests)));

    internal SharpLinkRuntimeContextBuildPlan Compile()
        => _sharedContext?.GetSharedPlan() ?? Compile(_generatedManifestSource);

    /// <summary>
    /// Validates and freezes the Context inputs without allocating Context-owned resources. Builders
    /// materialize the returned plan inside their synchronous construction transaction.
    /// </summary>
    internal SharpLinkRuntimeContextBuildPlan Compile(IGeneratedManifestSource manifestSource)
    {
        ArgumentNullException.ThrowIfNull(manifestSource);
        if (_hosted && _sharedContext is null)
            throw new InvalidOperationException("The shared runtime must be resolved by the SharpLink hosted service.");
        if (_sharedContext is not null)
        {
            var shared = _sharedContext.GetSharedPlan();
            var requested = manifestSource.CreateSnapshot();
            if (!shared.GeneratedManifests.SequenceEqual(requested, ReferenceEqualityComparer.Instance))
                throw new InvalidOperationException("The cluster and the shared context require the same generated manifest snapshot.");
            return shared;
        }
        var options = _options.CloneValidated();
        var concurrency = _concurrency.CloneValidated();
        var bufferPool = _bufferPool.CloneValidated();
        var generatedManifests = GeneratedManifestSnapshot.Capture(manifestSource);
        generatedManifests.ValidateForPlanCompilation();
        return new SharpLinkRuntimeContextBuildPlan(
            options,
            concurrency,
            bufferPool,
            _timeProvider,
            generatedManifests);
    }

    private static SharpLinkRuntimeContext MaterializeStandalone(SharpLinkRuntimeContextBuildPlan plan)
    {
        using var transaction = new SynchronousBuildTransaction();
        try
        {
            var context = transaction.Own(
                plan.Materialize(),
                static value => value.Dispose(),
                SynchronousBuildResourceMetadata.FrameworkOwned("Standalone RuntimeContext"));
            context.EnableSharing(plan);
            transaction.Commit();
            return context;
        }
        catch (Exception buildException)
        {
            transaction.Rollback(buildException);
            throw new System.Diagnostics.UnreachableException();
        }
    }
}
