using System.Buffers;
using SharpLink.Abstractions;
using SharpLink.Abstractions.Generated;
using SharpLink.Client;

namespace SharpLink.Schema;

// DynamicClient and the JSON-RPC gateway validate documents before projecting their
// methods. The native client binds only the resulting generated method descriptors.
internal static class SchemaChannelProjection
{
    // Keep the validated wire width when projecting a scalar stream into a
    // variable-sized local representation. A generated nullable can omit its
    // entire payload, unlike the two fixed nullable layouts.
    internal static IRpcCodec<T> StreamOutput<T>(SharpLinkContractSchema schema, int index, IRpcCodec<T> codec)
    {
        var shape = WireShape.Get(schema, index);
        int width = shape.Descriptor.Kind is SchemaTypeKind.Nullable or SchemaTypeKind.BuiltInNullable
            ? shape.MarkerBytes + shape.AbsentPayloadBytes : shape.ScalarBytes;
        return width == 0 ? codec : new ScalarOutput<T>(codec, width);
    }

    private sealed class ScalarOutput<T>(IRpcCodec<T> codec, int width) : IRpcCodec<T>, IScalarStreamCodec
    {
        public int ScalarBytes => width;
        public void Serialize(in T value, IBufferWriter<byte> buffer) => codec.Serialize(value, buffer);
        public T? Deserialize(in ReadOnlySequence<byte> buffer) => codec.Deserialize(buffer);
    }

    internal static IRpcContractChannel Create(SharpLinkClient client, SharpLinkSchemaEntry entry,
        SharpLinkContractSchema schema, out SharpLinkGeneratedMethodDescriptor[] descriptors)
    {
        descriptors = Project(entry, schema);
        return client.CreateSchemaChannel(entry.ContractName, entry.ContractId, entry.AssemblyHash, descriptors);
    }

    internal static void RequireBindings(SharpLinkContractSchema schema)
    {
        foreach (var method in schema.Methods)
            if (method.CodecIdentity is null)
                throw new SharpLinkException(SharpLinkErrorCode.FailedPrecondition,
                    $"Method '{method.Name}' has no schema binding. Fetch the current schema.");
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
