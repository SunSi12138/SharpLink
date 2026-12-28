using System.Reflection;

namespace SharpLink.Client;

internal sealed partial class ClientAssemblyRegistry
{
    internal RpcLocalContract CapturePreparedLocalContract(Type contractType) =>
        CreatePreparedLocalContract(ResolvePreparedLocalRegistration(contractType));

    internal SharpLinkClient.ClientProxyRegistration ResolvePreparedLocalRegistration(Type contractType)
    {
        lock (_gate)
        {
            if (_proxyLookup.TryGetValue(contractType, out var registration) && IsPreparedLocalContractCurrent(registration))
                return registration;
        }
        throw MissingPreparedLocalContract();
    }

    internal RpcLocalContract CapturePreparedLocalContract(Assembly assembly, long contractId)
    {
        lock (_gate)
        {
            foreach (var registration in _proxyLookup.Capture().Values)
                if (registration.Descriptor.ContractId == contractId &&
                    ReferenceEquals(registration.Descriptor.ContractType.Assembly, assembly) && IsPreparedLocalContractCurrent(registration))
                    return CreatePreparedLocalContract(registration);
        }
        throw MissingPreparedLocalContract();
    }

    internal SharpLinkClient.ClientProxyRegistration ResolvePreparedLocalContract(RpcLocalContract local)
    {
        if (local.Issuer != _versionInventoryEpoch)
            throw new SharpLinkException(SharpLinkErrorCode.FailedPrecondition, "The local contract belongs to another client.");

        lock (_gate)
        {
            foreach (var registration in _proxyLookup.Capture().Values)
                if (registration.Descriptor.ContractId == local.ContractId && registration.AssemblyFingerprint == local.Hash &&
                    ResolvePreparedLocalGeneration(registration) == local.Generation && IsPreparedLocalContractCurrent(registration))
                    return registration;
        }
        throw MissingPreparedLocalContract();
    }

    private RpcLocalContract CreatePreparedLocalContract(SharpLinkClient.ClientProxyRegistration registration) =>
        new(_versionInventoryEpoch, ResolvePreparedLocalGeneration(registration), registration.Descriptor.ContractId,
            registration.AssemblyFingerprint);

    private static long ResolvePreparedLocalGeneration(SharpLinkClient.ClientProxyRegistration registration) =>
        registration.Module?.VersionPublication ?? StaticVersionPublication;

    private bool IsPreparedLocalContractCurrent(SharpLinkClient.ClientProxyRegistration registration) =>
        !_shutdownStarted && (registration.Module is null || registration.Module.State == SharpLinkDynamicModuleState.Running);

    private void CarryVersionResumeReceipts(SharpLinkDynamicModule previous, SharpLinkDynamicModule replacement,
        FrozenDictionary<Type, SharpLinkClient.ClientProxyRegistration> candidate)
    {
        if (previous.Manifest.RpcAssemblyHash != replacement.Manifest.RpcAssemblyHash)
        {
            // An explicit local replacement is a cut away from that exact
            // publication. Do not silently rebind to a stale predecessor.
            foreach (var registration in candidate.Values)
                if (ReferenceEquals(registration.Module, replacement))
                    registration.ContractPreparationState.SupersededFingerprint = previous.Manifest.RpcAssemblyHash;
            return;
        }
        var sources = _proxyLookup.Capture().Values
            .Where(registration => ReferenceEquals(registration.Module, previous))
            .ToDictionary(registration => registration.Descriptor.ContractId);
        foreach (var registration in candidate.Values)
        {
            if (ReferenceEquals(registration.Module, replacement) &&
                sources.TryGetValue(registration.Descriptor.ContractId, out var source))
                registration.ContractPreparationState.InheritResumeReceipts(source.ContractPreparationState);
        }
    }

    private static SharpLinkException MissingPreparedLocalContract() =>
        new(SharpLinkErrorCode.Unavailable, "That local RPC contract registration is not current on this client.");
}
