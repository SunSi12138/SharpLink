namespace SharpLink.Server;

internal sealed partial class SharpLinkServer
{
    // A second contract-only module supplies local CLR types for a future
    // service. It neither publishes routes nor replaces an existing service.
    private SharpLinkAssemblyRegistrationError? ValidateContractRevisions(
        ISharpLinkGeneratedAssemblyManifest incoming, SharpLinkDynamicModule[] currentModules)
    {
        if (incoming.Contracts.Count == 0)
            return null;

        var declarations = incoming.Contracts.ToDictionary(static contract => contract.ContractId);
        foreach (var owner in EnumerateRegisteredManifests(currentModules))
        {
            foreach (var previous in owner.Contracts)
            {
                if (!declarations.TryGetValue(previous.ContractId, out var next))
                    continue;
                // Static declarations, combined contract/service assemblies and
                // duplicate copies of a revision keep their conflict semantics.
                if (incoming.Services.Count != 0 || owner.Services.Count != 0 ||
                    incoming.RpcAssemblyHash == owner.RpcAssemblyHash ||
                    !string.Equals(previous.ContractName, next.ContractName, StringComparison.Ordinal) ||
                    !ReferenceEquals(previous.ContractType.Assembly, owner.OwnerAssembly) ||
                    !ReferenceEquals(next.ContractType.Assembly, incoming.OwnerAssembly) ||
                    _staticManifests.Any(manifest => ReferenceEquals(manifest.OwnerAssembly, owner.OwnerAssembly)))
                {
                    return Conflict(SharpLinkAssemblyRegistrationErrorCode.ContractConflict, "Contract",
                        incoming, next.ContractName, next.ContractId, next.Fingerprint, owner, previous.Fingerprint);
                }
                if (!ServiceRegistration.PreservesMethods(previous, next))
                {
                    var conflict = Conflict(SharpLinkAssemblyRegistrationErrorCode.MethodConflict, "Method",
                        incoming, next.ContractName, next.ContractId, next.Fingerprint, owner, previous.Fingerprint);
                    var offered = next.Methods.ToDictionary(static method => method.MethodId);
                    var incompatible = previous.Methods.FirstOrDefault(method => method.SignatureHash == 0 || method.NativeBinding == 0 ||
                        !offered.TryGetValue(method.MethodId, out var other) || other.NativeBinding != method.NativeBinding)
                        ?? next.Methods.FirstOrDefault(static method => method.SignatureHash == 0 || method.NativeBinding == 0);
                    return incompatible is null ? conflict : conflict with
                    {
                        MethodId = incompatible.MethodId,
                        MethodName = incompatible.Name,
                        Message = $"Missing or incompatible method '{incompatible.Name}' ({incompatible.MethodId}). " +
                            conflict.Message
                    };
                }
            }
        }
        return null;
    }
}
