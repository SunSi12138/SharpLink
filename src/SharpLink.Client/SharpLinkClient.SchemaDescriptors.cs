namespace SharpLink.Client;

internal sealed partial class SharpLinkClient
{
    // WatchCanary and automatic preparation wake local registration waiters too.
    // Mounts only need connection and manifest publications. Allocate on first use.
    private TaskCompletionSource? _schemaCatalogChanged;

    internal Task SchemaCatalogChanged
    {
        get
        {
            if (Volatile.Read(ref _schemaCatalogChanged) is { } active) return active.Task;
            var fresh = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return (Interlocked.CompareExchange(ref _schemaCatalogChanged, fresh, null) ?? fresh).Task;
        }
    }

    private void PulseSchemaCatalog()
        => Interlocked.Exchange(ref _schemaCatalogChanged, null)?.TrySetResult();

    internal SharpLinkVersionConnection CaptureSchemaConnection()
        => new(RequireSingleVersionConnection(), null, null);

    // A superseded catalog may serve an unchanged contract during discovery only on
    // the original physical connection, with exactly the same advertised owner.
    internal bool StillAdvertises(SharpLinkVersionConnection selector, SharpLinkSchemaEntry entry)
    {
        if (Volatile.Read(ref _stopStarted) != 0 || !selector.TryGetConnection(out var connection) ||
            CaptureReadyPreparationConnections() is not [var single] ||
            !ReferenceEquals(single, connection) || !IsPreparationConnectionCurrent(connection))
            return false;
        foreach (var binding in Volatile.Read(ref _remoteContractManifestSnapshot))
            if (ReferenceEquals(binding.Session, connection.Session))
                return binding.Manifest.Contracts.TryGetValue(entry.ContractId, out var hash) && hash == entry.AssemblyHash;
        return false;
    }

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
