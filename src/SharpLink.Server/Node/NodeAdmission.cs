namespace SharpLink;

public sealed partial class SharpLinkNode
{
    private readonly Dictionary<long, int> _byContract = [];
    private readonly Dictionary<(long, string?, string), int> _byIdentity = [];
    private int _calls;

    private bool Visible(RpcRegistration owner, string endpoint, SharpLinkAuthenticationContext? auth)
        => owner.Exposure.Endpoints.Contains(endpoint) && _endpoints.TryGetValue(endpoint, out var policy)
           && (policy.Anonymous || auth != null) && auth?.IsExpiredOn(Clock) != true
           && (owner.Exposure.Scope is not { } scope || auth?.HasScope(scope) == true);

    internal IReadOnlyList<(SharpLinkGeneratedContractDescriptor Contract, ISharpLinkGeneratedAssemblyManifest Manifest)>
        Discover(PeerSession session)
    {
        lock (_gate)
        {
            if (_state != NodeState.Running || !_endpoints[session.EndpointName].Discoverable) return [];
            return _directory.Where(x => Visible(x.Value, session.EndpointName, session.Authentication))
                .Select(x => x.Value.Primary[x.Key]).Select(g => (g.Contract, g.Manifest)).ToArray();
        }
    }

    internal ServiceGeneration Select(PeerSession session, long contract)
    {
        lock (_gate)
        {
            if (_state != NodeState.Running || !_directory.TryGetValue(contract, out var owner) ||
                !Visible(owner, session.EndpointName, session.Authentication))
                throw new SharpLinkException(SharpLinkErrorCode.NotFound, "The contract is unavailable.");
            return Select(owner, contract);
        }
    }

    private static ServiceGeneration Select(RpcRegistration owner, long contract)
        => owner.Staged != null && Random.Shared.Next(100) < owner.Weight
            ? owner.Staged[contract] : owner.Primary[contract];

    internal bool CanDiscoverGateway(RpcRegistration registration, string endpoint, SharpLinkAuthenticationContext? auth)
    {
        lock (_gate) return _state == NodeState.Running && registration.Removed == null &&
            _endpoints.TryGetValue(endpoint, out var policy) && policy is { Listen: null, Dial: null, Discoverable: true } &&
            Visible(registration, endpoint, auth);
    }

    internal RpcServiceCall<T> Acquire<T>(RpcRegistration? registration, string endpoint, SharpLinkAuthenticationContext? auth,
        long contract, long methodId, long? generation)
    {
        lock (_gate)
        {
            if (_state != NodeState.Running)
                throw new SharpLinkException(SharpLinkErrorCode.Unavailable, "Node is draining.");
            if (registration != null)
            {
                if (!_endpoints.TryGetValue(endpoint, out var policy) || policy.Listen != null || policy.Dial != null)
                    throw new SharpLinkException(SharpLinkErrorCode.AuthorizationDenied, "Invalid gateway endpoint.");
                contract = registration.Primary.Keys.SingleOrDefault();
            }
            if (!_directory.TryGetValue(contract, out var owner) || registration != null && registration != owner)
                throw new SharpLinkException(SharpLinkErrorCode.RouteRetired, "The service was retired.");
            if (!Visible(owner, endpoint, auth))
                throw new SharpLinkException(SharpLinkErrorCode.AuthorizationDenied, "Method access denied.");
            var service = generation == null ? Select(owner, contract) :
                owner.Primary[contract].Generation == generation ? owner.Primary[contract] : owner.Staged?[contract];
            if (service == null || generation != null && service.Generation != generation ||
                !service.Methods.TryGetValue(methodId, out var method))
                throw new SharpLinkException(SharpLinkErrorCode.RouteRetired, "The method route was retired.");
            var identity = auth?.Subject ?? string.Empty;
            var key = (contract, auth?.TenantId, identity);
            var contractCalls = _byContract.GetValueOrDefault(contract);
            var identityCalls = _byIdentity.GetValueOrDefault(key);
            if (_calls >= Limits.MaxCalls || contractCalls >= Limits.MaxCallsPerContract || identityCalls >= Limits.MaxCallsPerIdentity)
                throw new SharpLinkException(SharpLinkErrorCode.ResourceExhausted,
                    identityCalls >= Limits.MaxCallsPerIdentity ? SharpLinkErrorDetails.ResourceExhausted.AdmissionPartitionCapacity :
                    SharpLinkErrorDetails.ResourceExhausted.AdmissionConcurrency, "Business capacity exhausted.");
            _calls++;
            _byContract[contract] = contractCalls + 1;
            _byIdentity[key] = identityCalls + 1;
            var stream = method.Descriptor.HasClientStreams || method.Descriptor.Kind is RpcMethodKind.ServerStreaming or RpcMethodKind.DuplexStreaming;
            service.Acquire(stream);
            return new(this, service, method, identity, auth?.TenantId, stream, _inbound.Enter(stream));
        }
    }

    internal void Return(ServiceGeneration service, string identity, string? tenant, bool stream)
    {
        lock (_gate)
        {
            var contract = service.Contract.ContractId;
            var key = (contract, tenant, identity);
            --_calls;
            if (--_byContract[contract] == 0) _byContract.Remove(contract);
            if (--_byIdentity[key] == 0) _byIdentity.Remove(key);
            service.Release(stream);
        }
    }

    internal async ValueTask CloseSessionAsync(string sessionId)
    {
        ServiceGeneration[] current;
        lock (_gate) current = _directory.Values.Distinct().SelectMany(AllGenerations).ToArray();
        foreach (var generation in current) await generation.CloseSessionAsync(sessionId).ConfigureAwait(false);
    }
}
