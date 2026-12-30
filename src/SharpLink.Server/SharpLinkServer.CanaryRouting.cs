namespace SharpLink.Server;

public static partial class SharpLinkServerCanaryExtensions
{
    /// <summary>
    /// Sets a local policy for new, unqualified bindings of a staged contract, including
    /// handshake bindings. Pass null to detach it. The policy is cleared when either generation exits.
    /// </summary>
    /// <remarks>
    /// Called only for compatible choices. A binding has no request method or metadata, so the
    /// context supplies a zero method ID and null metadata. Use a weighted policy for a split by
    /// binding. Existing route IDs and exact version requests are never redirected. Per-request
    /// routing, health sampling and instant rollback on established sessions are client features.
    /// </remarks>
    public static void SetCanaryRouter(this ISharpLinkServer server, long contractId, ISharpLinkGenerationRouter? router)
    {
        ArgumentNullException.ThrowIfNull(server);
        if (server is not SharpLinkServer builtIn)
            throw new NotSupportedException("This server does not support same-session canaries.");
        builtIn.ConfigureCanaryRouter(contractId, router);
    }
}

internal sealed partial class SharpLinkServer
{
    // Only the enabled registration owns the policy. No service or module escapes
    // the registry lock into the callback, even when the callback itself unregisters R2.
    private sealed class BindingPolicy(ISharpLinkGenerationRouter router, VersionTarget target)
    {
        internal ISharpLinkGenerationRouter Router { get; } = router;
        internal VersionTarget Target { get; } = target;
    }

    private volatile Dictionary<long, BindingPolicy>? _bindingPolicies;

    internal void ConfigureCanaryRouter(long contract, ISharpLinkGenerationRouter? router)
    {
        lock (_registryGate)
        {
            if (router is null)
            {
                if (_bindingPolicies is { } active && active.Remove(contract) && active.Count == 0)
                    _bindingPolicies = null;
                return;
            }
            if (!Volatile.Read(ref _services).TryGetValue(contract, out var service) ||
                service.Module is not { } module || !_canaries.TryGetValue(module, out var pair) ||
                !_detachedModuleServices.TryGetValue(pair.Primary, out var originals) ||
                !originals.Any(previous => previous.GenerationContractId == contract))
                throw new InvalidOperationException("Stage both generations of the requested contract first.");
            (_bindingPolicies ??= [])[contract] = new(router, service.VersionTarget);
        }
    }

    private void RemoveBindingPoliciesLocked(SharpLinkDynamicModule candidate)
    {
        if (_bindingPolicies is not { } active)
            return;
        foreach (var (contract, policy) in active)
            if (policy.Target.Registration == candidate.VersionRegistration)
                active.Remove(contract);
        if (active.Count == 0)
            _bindingPolicies = null;
    }

    private BindingPolicy? ChooseCanaryBinding(ServerConnectionState connection, ContractBind bind,
        ReadOnlySpan<HandshakeMethod> methods)
    {
        if (bind.Expected != default || _bindingPolicies is null)
            return null;
        BindingPolicy policy;
        SharpLinkGenerationContext context;
        lock (_registryGate)
        {
            if (_bindingPolicies is not { } policies || !policies.TryGetValue(bind.Contract, out policy!) ||
                !TryResolveGenerationLocked(bind, out var primary, methods) ||
                !Volatile.Read(ref _services).TryGetValue(bind.Contract, out var candidate) ||
                ReferenceEquals(primary, candidate) || candidate.VersionTarget != policy.Target ||
                connection.PortableOnly && (!primary.IsPortableContract || !candidate.IsPortableContract) ||
                bind.RequireRegisteredFingerprint && candidate.RegisteredContractFingerprint != bind.Hash ||
                !primary.IsHandshakeCompatible(methods, primary.AcceptsGenerationFingerprint(bind.Hash)) ||
                !candidate.IsHandshakeCompatible(methods, candidate.AcceptsGenerationFingerprint(bind.Hash)))
                return null;
            context = new(bind.Contract, 0, null, primary.VersionTarget.Publication, policy.Target.Publication);
        }
        // A callback must never run inside the registry gate. The installation path
        // verifies registration identity again and repeats ordinary admission checks.
        return policy.Router.UseCanary(in context) ? policy : null;
    }

    private BindingPolicy?[]? ChooseHandshakeCanaries(ServerConnectionState connection,
        ReadOnlySpan<HandshakeBinding> desired)
    {
        if (_bindingPolicies is null)
            return null;
        BindingPolicy?[]? choices = null;
        for (var i = 0; i < desired.Length; i++)
            if (ChooseCanaryBinding(connection, desired[i].Bind, desired[i].Methods) is { } policy)
                (choices ??= new BindingPolicy?[desired.Length])[i] = policy;
        return choices;
    }
}
