namespace SharpLink.Server;

public partial class SharpLinkServerBuilder
{
    /// <summary>Uses an application-owned provider for service dependencies and per-call scopes.</summary>
    /// <remarks>In hosted mode this explicit provider takes precedence over the Host provider.</remarks>
    public SharpLinkServerBuilder UseServiceProvider(IServiceProvider serviceProvider)
    {
        Configure(() =>
        {
            ArgumentNullException.ThrowIfNull(serviceProvider);
            _serviceProvider = serviceProvider;
        });
        return this;
    }

    /// <summary>Disables automatic service exposure for this builder; explicitly enabled and replaced services remain.</summary>
    public SharpLinkServerBuilder DisableAutomaticServiceRegistration()
    {
        Configure(() => _automaticServiceRegistration = false);
        return this;
    }

    /// <summary>Requires a service for this contract and cancels its previous exclusion.</summary>
    /// <remarks>The last explicit instance or factory takes precedence over the generated service.</remarks>
    public SharpLinkServerBuilder EnableService<TContract>()
        where TContract : class, IService
    {
        Configure(() =>
        {
            _excludedServices.Remove(typeof(TContract));
            _enabledServices.Add(typeof(TContract));
        });
        return this;
    }

    /// <summary>Excludes the generated service for a contract from this builder.</summary>
    /// <remarks>
    /// <see cref="Build"/> rejects an exclusion combined with AddService or ReplaceService for the same
    /// contract in either order. Use <c>EnableService&lt;TContract&gt;()</c> to cancel the exclusion.
    /// </remarks>
    public SharpLinkServerBuilder ExcludeService<TContract>()
        where TContract : class, IService
    {
        Configure(() =>
        {
            _enabledServices.Remove(typeof(TContract));
            _excludedServices.Add(typeof(TContract));
        });
        return this;
    }

    /// <summary>Replaces an automatically generated service with a caller-owned singleton instance.</summary>
    /// <remarks>If this contract is excluded, call <c>EnableService&lt;TContract&gt;()</c> before building.</remarks>
    public SharpLinkServerBuilder ReplaceService<TContract>(TContract instance)
        where TContract : class, IService
    {
        Configure(() =>
        {
            ArgumentNullException.ThrowIfNull(instance);
            _replacementServices[typeof(TContract)] = new ReplacementServiceDefinition(
                instance,
                Factory: null,
                SharpLinkServiceLifetime.Singleton,
                CallerOwned: true);
        });
        return this;
    }

    /// <summary>Replaces an automatically generated service with a provider-aware factory.</summary>
    /// <remarks>If this contract is excluded, call <c>EnableService&lt;TContract&gt;()</c> before building.</remarks>
    public SharpLinkServerBuilder ReplaceService<TContract>(
        Func<IServiceProvider, TContract> factory,
        SharpLinkServiceLifetime lifetime = SharpLinkServiceLifetime.Singleton)
        where TContract : class, IService
    {
        Configure(() =>
        {
            ArgumentNullException.ThrowIfNull(factory);
            ValidateLifetime(lifetime);
            _replacementServices[typeof(TContract)] = new ReplacementServiceDefinition(
                Instance: null,
                provider => factory(provider) ?? throw new InvalidOperationException(
                    $"Replacement factory for '{typeof(TContract).FullName}' returned null."),
                lifetime,
                CallerOwned: false);
        });
        return this;
    }

    private static ServerServiceRegistrationPlanEntry[] CompileServicePlan(
        IReadOnlyList<ISharpLinkGeneratedAssemblyManifest> manifests,
        bool automaticServiceRegistration,
        FrozenSet<Type> enabledServices,
        FrozenSet<Type> excludedServices,
        IReadOnlyList<KeyValuePair<Type, ReplacementServiceDefinition>> replacementServices)
    {
        var replacementTypes = new HashSet<Type>(replacementServices.Count);
        for (var replacementIndex = 0; replacementIndex < replacementServices.Count; replacementIndex++)
        {
            var contractType = replacementServices[replacementIndex].Key;
            if (excludedServices.Contains(contractType))
            {
                throw new InvalidOperationException(
                    $"Contract '{contractType.FullName}' is both excluded by ExcludeService and explicitly registered " +
                    $"by AddService or ReplaceService. Call EnableService<{contractType.Name}>() to cancel the exclusion " +
                    "or remove the explicit registration.");
            }
            replacementTypes.Add(contractType);
        }

        var contracts = new Dictionary<long, (SharpLinkGeneratedContractDescriptor Descriptor, ISharpLinkGeneratedAssemblyManifest Manifest)>();
        var services = new Dictionary<long, (SharpLinkGeneratedServiceDescriptor Descriptor, ISharpLinkGeneratedAssemblyManifest Manifest)>();
        for (var manifestIndex = 0; manifestIndex < manifests.Count; manifestIndex++)
        {
            var manifest = manifests[manifestIndex];
            ValidateManifest(manifest);
            for (var index = 0; index < manifest.Contracts.Count; index++)
            {
                var incoming = manifest.Contracts[index];
                if (contracts.TryGetValue(incoming.ContractId, out var existing))
                    throw CreateBuildConflict("Contract", incoming, manifest, existing.Descriptor, existing.Manifest);
                contracts.Add(incoming.ContractId, (incoming, manifest));
            }
            for (var index = 0; index < manifest.Services.Count; index++)
            {
                var incoming = manifest.Services[index];
                if (services.TryGetValue(incoming.ContractId, out var existing) &&
                    !replacementTypes.Contains(incoming.ContractType))
                {
                    throw CreateBuildConflict("Service", incoming, manifest, existing.Descriptor, existing.Manifest);
                }
                services.TryAdd(incoming.ContractId, (incoming, manifest));
            }
        }

        var definitions = new List<ServerServiceRegistrationPlanEntry>(services.Count);
        var foundEnabled = new HashSet<Type>();
        foreach (var pair in services)
        {
            var service = pair.Value.Descriptor;
            if (replacementTypes.Contains(service.ContractType))
                continue;
            var explicitlyEnabled = enabledServices.Contains(service.ContractType);
            if (explicitlyEnabled)
                foundEnabled.Add(service.ContractType);
            if ((!automaticServiceRegistration && !explicitlyEnabled) || excludedServices.Contains(service.ContractType))
                continue;
            if (!contracts.TryGetValue(service.ContractId, out var contract) ||
                !ReferenceEquals(contract.Descriptor.ContractType, service.ContractType))
            {
                throw new InvalidOperationException(
                    $"Generated service '{service.ImplementationName}' requires contract '{service.ContractName}' " +
                    $"({service.ContractId}), but its contract-owned manifest is not loaded.");
            }
            definitions.Add(new ServerServiceRegistrationPlanEntry(
                service.ContractId,
                new ServerServiceRegistrationPlan(
                    service.ContractType,
                    service.ImplementationName,
                    contract.Descriptor.StubFactory,
                    service.Lifetime,
                    service.Activator,
                    instance: null,
                    callerOwned: false,
                    service.Dependencies)));
        }

        for (var replacementIndex = 0; replacementIndex < replacementServices.Count; replacementIndex++)
        {
            var replacement = replacementServices[replacementIndex];
            var contract = contracts.Values.FirstOrDefault(candidate =>
                ReferenceEquals(candidate.Descriptor.ContractType, replacement.Key));
            if (contract.Descriptor is null)
            {
                throw new InvalidOperationException(
                    $"Generated contract '{replacement.Key.FullName}' required by ReplaceService was not found.");
            }
            var value = replacement.Value;
            definitions.Add(new ServerServiceRegistrationPlanEntry(
                contract.Descriptor.ContractId,
                new ServerServiceRegistrationPlan(
                    replacement.Key,
                    replacement.Key.FullName ?? replacement.Key.Name,
                    contract.Descriptor.StubFactory,
                    value.Lifetime,
                    value.Factory,
                    value.Instance,
                    value.CallerOwned,
                    [])));
            foundEnabled.Add(replacement.Key);
        }

        foreach (var required in enabledServices)
        {
            if (!foundEnabled.Contains(required))
            {
                throw new InvalidOperationException(
                    $"Generated service for required contract '{required.FullName}' was not found.");
            }
        }
        return [.. definitions];
    }

    private static void ValidateManifest(ISharpLinkGeneratedAssemblyManifest manifest)
        => SharpLinkGeneratedManifestCompatibility.ThrowIfIncompatible(manifest);

    private static InvalidOperationException CreateBuildConflict(
        string kind,
        SharpLinkGeneratedContractDescriptor incoming,
        ISharpLinkGeneratedAssemblyManifest incomingManifest,
        SharpLinkGeneratedContractDescriptor existing,
        ISharpLinkGeneratedAssemblyManifest existingManifest)
        => new(
            $"{kind} conflict for '{incoming.ContractName}' ({incoming.ContractId}). " +
            $"Incoming Assembly='{incomingManifest.OwnerAssembly.FullName}', " +
            $"ALC='{SharpLinkAssemblyManifestLoader.GetLoadContextIdentity(incomingManifest.OwnerAssembly)}', " +
            $"Fingerprint='{incoming.Fingerprint}'; Existing Assembly='{existingManifest.OwnerAssembly.FullName}', " +
            $"ALC='{SharpLinkAssemblyManifestLoader.GetLoadContextIdentity(existingManifest.OwnerAssembly)}', " +
            $"Fingerprint='{existing.Fingerprint}'.");

    private static InvalidOperationException CreateBuildConflict(
        string kind,
        SharpLinkGeneratedServiceDescriptor incoming,
        ISharpLinkGeneratedAssemblyManifest incomingManifest,
        SharpLinkGeneratedServiceDescriptor existing,
        ISharpLinkGeneratedAssemblyManifest existingManifest)
        => new(
            $"{kind} conflict for '{incoming.ContractName}' ({incoming.ContractId}). " +
            $"Incoming Service='{incoming.ImplementationName}', Assembly='{incomingManifest.OwnerAssembly.FullName}', " +
            $"ALC='{SharpLinkAssemblyManifestLoader.GetLoadContextIdentity(incomingManifest.OwnerAssembly)}', " +
            $"Fingerprint='{incoming.Fingerprint}'; Existing Service='{existing.ImplementationName}', " +
            $"Assembly='{existingManifest.OwnerAssembly.FullName}', " +
            $"ALC='{SharpLinkAssemblyManifestLoader.GetLoadContextIdentity(existingManifest.OwnerAssembly)}', " +
            $"Fingerprint='{existing.Fingerprint}'.");

    private static void ValidateLifetime(SharpLinkServiceLifetime lifetime)
    {
        if (lifetime is not SharpLinkServiceLifetime.Singleton and
            not SharpLinkServiceLifetime.Connection and
            not SharpLinkServiceLifetime.Call)
        {
            throw new ArgumentOutOfRangeException(nameof(lifetime));
        }
    }
}
