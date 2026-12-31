using SharpLink.Abstractions;
using SharpLink.Abstractions.Generated;
using SharpLink.Client;

namespace SharpLink.Schema;

// DynamicClient and the JSON-RPC gateway validate documents before projecting their
// methods. The native client binds only the resulting generated method descriptors.
internal static class SchemaChannelProjection
{
    internal static IRpcContractChannel Create(SharpLinkClient client, SharpLinkSchemaEntry entry,
        SharpLinkContractSchema schema, out SharpLinkGeneratedMethodDescriptor[] descriptors)
    {
        descriptors = Project(entry, schema);
        return client.CreateSchemaChannel(entry.ContractName, entry.ContractId, entry.AssemblyHash, descriptors);
    }

    internal static SharpLinkGeneratedMethodDescriptor[] Project(SharpLinkSchemaEntry entry, SharpLinkContractSchema schema)
    {
        var name = schema.Namespace.Length == 0 ? schema.ContractName : schema.Namespace + "." + schema.ContractName;
        if (entry.ContractId != schema.ContractId || entry.ContractName != name || entry.AssemblyHash.IsEmpty)
            throw new SharpLinkException(SharpLinkErrorCode.FailedPrecondition, "The schema identity does not match its discovery entry.");
        var descriptors = new SharpLinkGeneratedMethodDescriptor[schema.Methods.Count];
        for (var i = 0; i < descriptors.Length; i++)
        {
            var method = schema.Methods[i];
            if (method.RequestTypeIndex >= 0 && schema.Types[method.RequestTypeIndex].Kind != SchemaTypeKind.Arguments)
                throw new SharpLinkException(SharpLinkErrorCode.FailedPrecondition, $"Method '{method.Name}' is missing its RPC argument vector.");
            descriptors[i] = new(method.Name, TypeName(method.RequestTypeIndex), TypeName(method.ResponseTypeIndex),
                method.SignatureHash.ToString("x16", System.Globalization.CultureInfo.InvariantCulture),
                DescribeInvocation(schema.ContractId, method))
            { SignatureHash = method.SignatureHash };
        }
        return descriptors;

        string TypeName(int index) => index < 0 ? "" : schema.Types[index].Name;
    }

    internal static RpcMethodDescriptor DescribeInvocation(long contractId, SchemaMethodDescriptor method)
    {
        var count = method.Streams?.Count ?? 0;
        if (count > ushort.MaxValue) throw new SharpLinkException(SharpLinkErrorCode.InvalidArgument, "Too many input streams.");
        var output = method.Kind is SchemaMethodKind.ServerStream or SchemaMethodKind.Duplex ||
            method.Kind == SchemaMethodKind.NamedStream && method.HasStreamResponse;
        if (output && method.ResponseTypeIndex < 0)
            throw new SharpLinkException(SharpLinkErrorCode.FailedPrecondition, "An output stream must declare an item type.");
        var kind = method.IsOneWay ? RpcMethodKind.OneWay
            : output ? count == 0 ? RpcMethodKind.ServerStreaming : RpcMethodKind.DuplexStreaming
            : count == 0 ? RpcMethodKind.Unary : RpcMethodKind.ClientStreaming;
        return new RpcMethodDescriptor(contractId, method.MethodId, kind, method.ResponseTypeIndex >= 0,
            count != 0, method.HasTimeoutAttribute, method.TimeoutTicks is { } ticks ? TimeSpan.FromTicks(ticks) : null,
            method.IsIdempotent, count, method.ResponseNullable)
        {
            SupportsCancellation = method.HasCancellationToken || output || count != 0
        };
    }
}
