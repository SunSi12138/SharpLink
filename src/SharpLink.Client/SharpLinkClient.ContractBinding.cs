using System.Reflection;

namespace SharpLink.Client;

internal sealed partial class SharpLinkClient
{
    private readonly Lock _remoteContractManifestGate = new();
    private readonly Dictionary<RpcSession, ProtocolV2ContractManifest> _remoteContractManifests = [];
    private RemoteContractManifestBinding[] _remoteContractManifestSnapshot = [];

    private void PublishRemoteContractManifest(
        RpcSession session,
        ProtocolV2ContractManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(manifest);

        lock (_remoteContractManifestGate)
        {
            // A 4.0 server can send a buffered manifest after GoAway. Its
            // contents are still validated, but a retiring session must not
            // advertise new work or reappear after terminal removal.
            if (!session.IsConnected || session.IsDraining)
                return;
            if (_remoteContractManifests.TryGetValue(session, out var current))
            {
                if (manifest.Generation < current.Generation)
                    return;
                _remoteContractManifests[session] = manifest;
            }
            else
                _remoteContractManifests.Add(session, manifest);

            PublishManifestSnapshotLocked();
        }
        PulseSchemaCatalog();
        PulseRemoteContractWaiters();
    }

    internal void RemoveRemoteContractManifest(RpcSession session)
    {
        lock (_remoteContractManifestGate)
        {
            // A replacement may already be ready on the very same endpoint.
            if (!_remoteContractManifests.Remove(session))
                return;
            PublishManifestSnapshotLocked();
        }
        PulseSchemaCatalog();
        PulseRemoteContractWaiters();
    }

    private void PublishManifestSnapshotLocked()
    {
        var snapshot = new RemoteContractManifestBinding[_remoteContractManifests.Count];
        var index = 0;
        foreach (var pair in _remoteContractManifests)
            snapshot[index++] = new RemoteContractManifestBinding(pair.Key, pair.Value);
        Volatile.Write(ref _remoteContractManifestSnapshot, snapshot);
    }

    private ISharpLinkGeneratedAssemblyManifest FindOwningManifest(ClientProxyRegistration registration)
        => _assemblyRegistry.FindOwningManifest(registration);

    private HandshakeMethod[]? ValidateRemoteContractOnConnection(ClientProxyRegistration registration, RpcSession session,
        PreparedGeneration? pin = null)
    {
        foreach (var binding in Volatile.Read(ref _remoteContractManifestSnapshot))
        {
            if (!ReferenceEquals(binding.Session, session))
                continue;
            if (registration.Descriptor.ContractType == typeof(DiscoveredContract))
            {
                // A new grant always requires the exact advertised owner, including after
                // reconnect. Only an opted-in live view may retain its original generation.
                if (!binding.Manifest.Contracts.TryGetValue(registration.Descriptor.ContractId, out var owner) ||
                    owner != registration.AssemblyFingerprint && (pin is null ||
                        !session.HasPinnedSchemaGeneration(registration.Descriptor.ContractId, registration.AssemblyFingerprint, owner, pin)))
                    throw new SharpLinkException(SharpLinkErrorCode.FailedPrecondition,
                        "The discovered contract changed. Fetch its current schema before invoking it.");
                return null;
            }
            return ValidateRemoteContractAssembly(registration, FindOwningManifest(registration),
                registration.AssemblyFingerprint, session, binding.Manifest);
        }
        throw PreparedBindingSite.Unavailable();
    }

    private static HandshakeMethod[]? ValidateRemoteContractAssembly(
        ClientProxyRegistration registration,
        ISharpLinkGeneratedAssemblyManifest localManifest,
        RpcHash128 localHash,
        RpcSession session,
        ProtocolV2ContractManifest remoteManifest)
    {
        var contract = registration.Descriptor;
        if (!remoteManifest.Contracts.TryGetValue(contract.ContractId, out var remoteHash))
        {
            throw new SharpLinkException(
                SharpLinkErrorCode.FailedPrecondition,
                $"Remote contract manifest does not advertise RPC contract '{contract.ContractName}' " +
                $"({contract.ContractId}). Local assembly='{localManifest.OwnerAssembly.FullName}', " +
                $"local RpcAssemblyHash='{localHash}', session='{session.Id}', " +
                $"remote manifest generation={remoteManifest.Generation}. " +
                "Contract acquisition was rejected before any RPC payload exchange.");
        }

        if (remoteHash == localHash)
            return null;

        // An assembly change may be additive. Bind only the local method set
        // and let the registry compare the generated signatures atomically.
        if (registration.ContractPreparationState.SupersededFingerprint != remoteHash &&
            contract.Methods.Count is > 0 and <= ContractBindingWire.MaxMethodRoutes &&
            contract.Methods.All(static method => method.SignatureHash != 0 && method.NativeBinding != 0) &&
            ContractBindingWire.AckBytes + ContractBindingWire.MethodRouteBytes * contract.Methods.Count <= session.NegotiatedMaxFramePayloadBytes)
            return contract.Methods.Select(static method =>
                new HandshakeMethod(method.MethodId, method.NativeBinding)).ToArray();

        throw new SharpLinkException(
            SharpLinkErrorCode.FailedPrecondition,
            $"RPC assembly compatibility mismatch for contract '{contract.ContractName}' ({contract.ContractId}). " +
            $"Local assembly='{localManifest.OwnerAssembly.FullName}', local RpcAssemblyHash='{localHash}'; " +
            $"remote RpcAssemblyHash='{remoteHash}', session='{session.Id}', " +
            $"remote manifest generation={remoteManifest.Generation}. " +
            "Contract acquisition was rejected before any RPC payload exchange.");
    }

    private readonly record struct RemoteContractManifestBinding(
        RpcSession Session,
        ProtocolV2ContractManifest Manifest);
}
