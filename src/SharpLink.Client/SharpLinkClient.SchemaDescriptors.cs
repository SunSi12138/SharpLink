namespace SharpLink.Client;

internal sealed partial class SharpLinkClient
{
    // Capture before listing. The readiness and manifest publications both invalidate
    // this signal, including a reconnect to a peer with the same assembly fingerprints.
    internal Task SchemaCatalogChanged => Volatile.Read(ref _remoteContractChanged).Task;

    // Both callers decode and validate the untrusted document in SharpLink.Schema.
    // This layer only projects the resulting descriptors onto the native binding API.
    internal IRpcContractChannel CreateSchemaChannel(SharpLinkSchemaEntry entry,
        SharpLinkContractSchema schema, out SharpLinkGeneratedMethodDescriptor[] descriptors)
    {
        var name = schema.Namespace.Length == 0 ? schema.ContractName : schema.Namespace + "." + schema.ContractName;
        if (entry.ContractId != schema.ContractId || entry.ContractName != name || entry.AssemblyHash.IsEmpty)
            throw new SharpLinkException(SharpLinkErrorCode.FailedPrecondition, "The schema identity does not match its discovery entry.");
        descriptors = new SharpLinkGeneratedMethodDescriptor[schema.Methods.Count];
        for (var i = 0; i < descriptors.Length; i++)
        {
            var method = schema.Methods[i];
            descriptors[i] = new(method.Name, TypeName(method.RequestTypeIndex), TypeName(method.ResponseTypeIndex),
                method.SignatureHash.ToString("x16", System.Globalization.CultureInfo.InvariantCulture),
                Describe(schema, method))
            { SignatureHash = method.SignatureHash };
        }
        return CreateSchemaChannel(entry.ContractName, entry.ContractId, entry.AssemblyHash, descriptors);

        string TypeName(int index) => index < 0 ? "" : schema.Types[index].Name;
    }

    private static RpcMethodDescriptor Describe(SharpLinkContractSchema schema, SchemaMethodDescriptor method)
    {
        if (method.RequestTypeIndex >= 0 && schema.Types[method.RequestTypeIndex].Kind != SchemaTypeKind.Arguments)
            throw new SharpLinkException(SharpLinkErrorCode.FailedPrecondition, $"Method '{method.Name}' is missing its RPC argument vector.");
        var count = method.Streams?.Count ?? 0;
        if (count > ushort.MaxValue) throw new SharpLinkException(SharpLinkErrorCode.InvalidArgument, "Too many input streams.");
        var output = method.Kind is SchemaMethodKind.ServerStream or SchemaMethodKind.Duplex ||
            method.Kind == SchemaMethodKind.NamedStream && method.HasStreamResponse;
        if (output && method.ResponseTypeIndex < 0)
            throw new SharpLinkException(SharpLinkErrorCode.FailedPrecondition, "An output stream must declare an item type.");
        var kind = method.IsOneWay ? RpcMethodKind.OneWay
            : output ? count == 0 ? RpcMethodKind.ServerStreaming : RpcMethodKind.DuplexStreaming
            : count == 0 ? RpcMethodKind.Unary : RpcMethodKind.ClientStreaming;
        return new RpcMethodDescriptor(schema.ContractId, method.MethodId, kind, method.ResponseTypeIndex >= 0,
            count != 0, method.HasTimeoutAttribute, method.TimeoutTicks is { } ticks ? TimeSpan.FromTicks(ticks) : null,
            method.IsIdempotent, count, method.ResponseNullable)
        {
            SupportsCancellation = method.HasCancellationToken || output || count != 0
        };
    }
}
