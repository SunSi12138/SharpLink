namespace SharpLink.Generator;

public partial class RpcGenerator
{
    private sealed record RpcAssemblyIdentityModel(
        RpcHashValue AssemblyHash,
        ImmutableArray<RpcContractIdentityModel> Contracts);

    private sealed record RpcContractIdentityModel(
        long ContractId,
        RpcHashValue ContractHash,
        ImmutableArray<RpcMethodIdentityModel> Methods);

    private sealed record RpcMethodIdentityModel(
        long MethodId,
        RpcHashValue MethodHash,
        RpcHashValue WireHash);

    private static RpcAssemblyIdentityModel BuildRpcAssemblyIdentity(
        string assemblyLogicalIdentity,
        RpcInterfaceModel[] contracts,
        ImmutableArray<GeneratedCodecHashModel> codecHashes)
    {
        var codecHashByType = codecHashes.ToDictionary(
            static item => item.TypeName,
            static item => new RpcHashValue(item.High, item.Low),
            StringComparer.Ordinal);
        var contractIdentities = contracts
            .OrderBy(static contract => contract.Hash)
            .Select(contract => BuildContractIdentity(contract, codecHashByType))
            .ToImmutableArray();
        var assemblyParts = new List<string>
        {
            "rpc-assembly/v1",
            assemblyLogicalIdentity,
            contractIdentities.Length.ToString(InvariantCulture)
        };
        foreach (var contract in contractIdentities)
        {
            assemblyParts.Add(contract.ContractId.ToString(InvariantCulture));
            assemblyParts.Add(contract.ContractHash.ToHex());
        }

        return new RpcAssemblyIdentityModel(
            Hashing.GetSemanticHash(assemblyParts.ToArray()),
            contractIdentities);
    }

    private static RpcContractIdentityModel BuildContractIdentity(
        RpcInterfaceModel contract,
        IReadOnlyDictionary<string, RpcHashValue> codecHashes)
    {
        var methods = contract.Methods
            .OrderBy(static method => method.Hash)
            .Select(method => new RpcMethodIdentityModel(
                method.Hash,
                BuildMethodHash(method, codecHashes),
                BuildMethodHash(method, codecHashes, wire: true)))
            .ToImmutableArray();
        var parts = new List<string>
        {
            "contract/v1",
            contract.Hash.ToString(InvariantCulture),
            methods.Length.ToString(InvariantCulture)
        };
        foreach (var method in methods)
        {
            parts.Add(method.MethodId.ToString(InvariantCulture));
            parts.Add(method.WireHash.ToHex());
        }

        return new RpcContractIdentityModel(
            contract.Hash,
            Hashing.GetSemanticHash(parts.ToArray()),
            methods);
    }

    private static RpcHashValue BuildMethodHash(
        RpcMethodModel method,
        IReadOnlyDictionary<string, RpcHashValue> codecHashes, bool wire = false)
    {
        var codec = BuildCodecMethodHash(method, codecHashes);
        return method.SchemaShape is { } shape
            ? Hashing.GetSemanticHash(RpcSchemaShape.Bind(codec.ToHex(), wire ? shape.Wire : shape.Projection))
            : codec;
    }

    private static RpcHashValue BuildCodecMethodHash(
        RpcMethodModel method,
        IReadOnlyDictionary<string, RpcHashValue> codecHashes)
    {
        var payloadParameters = method.Parameters
            .Where(static parameter => !parameter.IsControl)
            .ToArray();
        var parts = RpcMethodSignature.Begin(method.Hash, GetMethodKind(method), method.HasCancellationToken,
            method.IsIdempotent, method.HasTimeoutAttribute, method.TimeoutTicks, payloadParameters.Length);
        for (var index = 0; index < payloadParameters.Length; index++)
        {
            var parameter = payloadParameters[index];
            var payloadType = parameter.IsStream
                ? parameter.StreamItemType ?? throw new InvalidOperationException(
                    $"Streaming RPC parameter '{parameter.Name}' has no item type.")
                : parameter.Type;
            RpcMethodSignature.AddParameter(parts, index, parameter.Name, parameter.IsStream,
                parameter.PayloadNullable, GetRequiredCodecHash(payloadType, codecHashes).ToHex());
        }

        if (method.IsVoid)
        {
            parts.Add("response:void");
        }
        else
        {
            var responseType = method.IsStreamReturn
                ? method.StreamItemType ?? throw new InvalidOperationException(
                    $"Streaming RPC method '{method.Name}' has no item type.")
                : method.GenericArgumentType ?? throw new InvalidOperationException(
                    $"RPC method '{method.Name}' has no response payload type.");
            RpcMethodSignature.AddResponse(parts, method.IsStreamReturn, method.ResponseNullable,
                GetRequiredCodecHash(responseType, codecHashes).ToHex());
        }

        return Hashing.GetSemanticHash(parts.ToArray());
    }

    private static RpcHashValue GetRequiredCodecHash(
        string typeName,
        IReadOnlyDictionary<string, RpcHashValue> codecHashes)
    {
        if (codecHashes.TryGetValue(typeName, out var hash))
            return hash;
        throw new InvalidOperationException(
            $"Final RPC Codec graph is missing deterministic identity for '{typeName}'.");
    }
}
