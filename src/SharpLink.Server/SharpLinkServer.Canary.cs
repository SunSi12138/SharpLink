using System.Reflection;

namespace SharpLink.Server;

/// <summary>Stages a second, compatible service generation without closing existing bindings.</summary>
public static partial class SharpLinkServerCanaryExtensions
{
    /// <summary>
    /// Publishes the candidate in the version inventory and broadcasts a catalog change.
    /// Existing routes stay live. After clients switch, unregister the primary to drain it.
    /// To discard the candidate instead, roll traffic back and unregister the candidate.
    /// </summary>
    public static ValueTask<SharpLinkAssemblyRegistrationResult> StageCanaryAsync(
        this ISharpLinkServer server, Assembly primary, Assembly candidate)
    {
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(primary);
        ArgumentNullException.ThrowIfNull(candidate);
        return server is SharpLinkServer builtIn
            ? builtIn.StageCanaryAsync(primary, candidate)
            : throw new NotSupportedException("This server does not support same-session canaries.");
    }
}

internal sealed partial class ServerConnectionState
{
    internal int PendingBindingRetirement;
}

internal sealed partial class ServiceRegistration
{
    private SharpLinkGeneratedContractDescriptor _contractDescriptor = null!;
    private RpcHash128? _previousFingerprint;
    private HashSet<long>? _previousMethods;

    internal long GenerationContractId => _contractDescriptor.ContractId;

    internal bool AcceptsGenerationFingerprint(RpcHash128 hash)
        => RegisteredContractFingerprint == hash || _previousFingerprint == hash;

    // Legacy fixed-length Bind has no method vector. Grant just the methods
    // of the fingerprint it presented, even after the primary has unloaded.
    internal HashSet<long>? GetPreviousMethods(RpcHash128 hash)
        => _previousFingerprint == hash ? _previousMethods : null;

    internal static bool PreservesMethods(SharpLinkGeneratedContractDescriptor primary,
        SharpLinkGeneratedContractDescriptor candidate)
    {
        if (primary.Methods.Count == 0 || candidate.Methods.Count < primary.Methods.Count ||
            primary.Methods.Any(static method => method.SignatureHash == 0 || method.NativeBinding == 0) ||
            candidate.Methods.Any(static method => method.SignatureHash == 0 || method.NativeBinding == 0))
            return false;
        var required = primary.Methods.ToDictionary(static method => method.MethodId, static method => method.NativeBinding);
        var available = candidate.Methods.ToDictionary(static method => method.MethodId, static method => method.NativeBinding);
        foreach (var (methodId, expectedHash) in required)
        {
            if (!available.TryGetValue(methodId, out var actualHash) || actualHash != expectedHash)
                return false;
        }
        return true;
    }

    // Only scalar wire identities may survive the previous registration's release.
    internal bool PreserveMethodsOf(ServiceRegistration primary)
    {
        var changed = RegisteredContractFingerprint != primary.RegisteredContractFingerprint;
        if (changed && !PreservesMethods(primary._contractDescriptor, _contractDescriptor))
            return false;
        if (!PreservesSchemaOf(primary))
            return false;
        if (changed)
        {
            _previousFingerprint = primary.RegisteredContractFingerprint;
            if (primary.PreparedMethods.Count < PreparedMethods.Count)
                _previousMethods = new(primary.PreparedMethods.Keys);
        }
        return true;
    }
}

internal sealed partial class SharpLinkServer
{
    // Guarded by _registryGate. The primary's services are owned by
    // _detachedModuleServices until it is drained or restored.
    private sealed record CanaryPair(SharpLinkDynamicModule Primary, SharpLinkDynamicModule Candidate);
    private readonly Dictionary<SharpLinkDynamicModule, CanaryPair> _canaries = [];

    internal async ValueTask<SharpLinkAssemblyRegistrationResult> StageCanaryAsync(
        Assembly primary, Assembly candidate)
    {
        var result = await ReplaceAssemblyCoreAsync(primary, candidate, TimeSpan.Zero, default,
            stageCanary: true).ConfigureAwait(false);
        return result.Succeeded ? SharpLinkAssemblyRegistrationResult.Success()
            : SharpLinkAssemblyRegistrationResult.Failure(result.Error!);
    }

    private static bool ValidateCanary(ServiceRegistration[] primary, SharpLinkDynamicModule candidate,
        FrozenDictionary<long, ServiceRegistration> services)
    {
        if (primary.Length == 0)
            return false;
        foreach (var previous in primary)
        {
            if (!services.TryGetValue(previous.GenerationContractId, out var next) ||
                !ReferenceEquals(candidate, next.Module) || !next.PreserveMethodsOf(previous))
                return false;
        }
        return true;
    }

    private void PublishCanaryLocked(SharpLinkDynamicModule primary, SharpLinkDynamicModule candidate,
        ServiceRegistration[] previous, FrozenDictionary<long, ServiceRegistration> services, long publication)
    {
        var pair = new CanaryPair(primary, candidate);
        _runtimeContext.AdoptGeneratedManifest(candidate.CodecRegistration);
        candidate.VersionPublication = _bindingPublicationGeneration = publication;
        _dynamicModules.Add(candidate.Assembly, candidate);
        _detachedModuleServices.Add(primary, previous);
        _canaries.Add(primary, pair);
        _canaries.Add(candidate, pair);
        Volatile.Write(ref _services, services);
        _registryGeneration++;
        ScheduleContractManifestPublish();
    }

    private bool TryResolveGenerationLocked(ContractBind bind, out ServiceRegistration service,
        ReadOnlySpan<HandshakeMethod> methods = default)
    {
        if (!Volatile.Read(ref _services).TryGetValue(bind.Contract, out service!))
            return false;
        if (service.Module is not { } module || !_canaries.TryGetValue(module, out var pair))
            return true;
        // Inventory advertises R2. Unqualified R1 clients still start on R1.
        // An exact bind issued by a local canary policy selects R2 on this same peer.
        if (!_detachedModuleServices.TryGetValue(pair.Primary, out var originals))
            return false;
        foreach (var previous in originals)
        {
            if (previous.GenerationContractId != bind.Contract)
                continue;

            // Prefer an actual owner over an inherited alias. In A -> B -> A,
            // B can still accept legacy A, but the returning A now owns it.
            // Ties remain on the primary unless a specific target was selected.
            if (bind.Expected == previous.VersionTarget ||
                bind.Expected == default && (previous.RegisteredContractFingerprint == bind.Hash ||
                    service.RegisteredContractFingerprint != bind.Hash && (methods.IsEmpty
                        ? previous.AcceptsGenerationFingerprint(bind.Hash)
                        : previous.IsHandshakeCompatible(methods, sameFingerprint: false))))
                service = previous;
            break;
        }
        return true;
    }

    // A paired release closes lookup immediately but does not revoke earlier
    // heads that already borrowed this binding on the same ordered connection.
    private void ReleaseClientBinding(ServerPreparedBindings bindings, long token)
    {
        lock (_registryGate)
        {
            SharpLinkDynamicModule? survivor = null;
            if (_canaries.Count != 0 && bindings.TryResolve(token, out var service) &&
                service.Module is { } module && _canaries.TryGetValue(module, out var pair))
                survivor = ReferenceEquals(module, pair.Primary) ? pair.Candidate : pair.Primary;
            bindings.Release(token, survivor, allowRefresh: true);
        }
    }

    private void FinishCanaryLocked(SharpLinkDynamicModule retiring)
    {
        if (!_canaries.TryGetValue(retiring, out var pair))
            return;
        if (ReferenceEquals(retiring, pair.Candidate))
        {
            // Restore only this group, preserving unrelated registrations published since staging.
            var current = Volatile.Read(ref _services);
            var restored = current.Where(item => !ReferenceEquals(item.Value.Module, retiring))
                .ToDictionary(static item => item.Key, static item => item.Value);
            if (!_detachedModuleServices.TryGetValue(pair.Primary, out var originals))
                throw new InvalidOperationException("Cannot roll back a canary without its primary registrations.");
            foreach (var previous in originals)
                restored.Add(previous.GenerationContractId, previous);
            var snapshot = restored.ToFrozenDictionary();
            _detachedModuleServices.Add(retiring,
                current.Values.Where(service => ReferenceEquals(service.Module, retiring)).ToArray());
            _detachedModuleServices.Remove(pair.Primary, out _);
            Volatile.Write(ref _services, snapshot);
        }
        RemoveBindingPoliciesLocked(pair.Candidate);
        _canaries.Remove(pair.Primary);
        _canaries.Remove(pair.Candidate);
    }
}
