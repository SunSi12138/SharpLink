namespace SharpLink;

public sealed partial class PeerSession : ISharpLinkSchemaPeer
{
    private const ushort ListSchemaOperation = 8;
    private const ushort GetSchemaOperation = 9;

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<SharpLinkSchemaEntry>> ListSchemasAsync(CancellationToken cancellationToken = default)
        => Array.AsReadOnly((await ReadPeerSchemaAsync(0, cancellationToken).ConfigureAwait(false)).Entries);

    /// <inheritdoc />
    public async ValueTask<SharpLinkSchemaDocument> GetSchemaAsync(long contractId, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfZero(contractId);
        var result = await ReadPeerSchemaAsync(contractId, cancellationToken).ConfigureAwait(false);
        return new(result.Entries[0], result.Document);
    }

    private async ValueTask<SchemaInventoryResult> ReadPeerSchemaAsync(long contractId, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var query = new ArrayBufferWriter<byte>(ContractBindingWire.SchemaQueryBytes);
        ContractBindingWire.WriteSchemaQuery(query, contractId);
        var bytes = await QueryAsync(contractId == 0 ? ListSchemaOperation : GetSchemaOperation,
            query.WrittenSpan.ToArray(), token).ConfigureAwait(false);
        var result = ContractBindingWire.ReadSchemaResult(new ReadOnlySequence<byte>(bytes), contractId);
        if (result.Status != default) throw new SharpLinkException(result.Status, "Peer schema query failed.");
        return result;
    }

    // Read a new authorized snapshot on every query. Neither a prior List nor a
    // cached schema document grants permission to bind or invoke a method.
    internal byte[] QuerySchema(ushort op, byte[] payload)
    {
        var id = ContractBindingWire.ReadSchemaQuery(new ReadOnlySequence<byte>(payload));
        if (op != (id == 0 ? ListSchemaOperation : GetSchemaOperation))
            throw new SharpLinkException(SharpLinkErrorCode.ProtocolViolation, "Invalid schema query operation.");
        var entries = new List<SharpLinkSchemaEntry>();
        ReadOnlyMemory<byte> document = default;
        foreach (var (contract, manifest) in _node.Discover(this))
        {
            if (id != 0 && id != contract.ContractId) continue;
            if (manifest is not ISharpLinkGeneratedSchemaManifest source || manifest.RpcAssemblyHash.IsEmpty) continue;
            var data = source.GetSchemaWithEnumMembers(contract.ContractType);
            if (data.Length > ContractBindingWire.MaxSchemaBytes) data = source.GetSchema(contract.ContractType);
            if (data.IsEmpty) continue;
            if (entries.Count >= ContractBindingWire.MaxSchemaContracts || data.Length > ContractBindingWire.MaxSchemaBytes)
                throw new SharpLinkException(SharpLinkErrorCode.ResourceExhausted, "Peer schema capacity exceeded.");
            entries.Add(new(contract.ContractId, contract.ContractName, manifest.RpcAssemblyHash));
            if (id != 0) document = data.ToArray();
        }
        if (id != 0 && entries.Count != 1)
            throw new SharpLinkException(SharpLinkErrorCode.NotFound, "No visible schema for this contract.");
        entries.Sort(static (left, right) => left.ContractId.CompareTo(right.ContractId));
        var result = new ArrayBufferWriter<byte>();
        ContractBindingWire.WriteSchemaResult(result, new(default, entries.ToArray(), document),
            ContractBindingWire.MaxSchemaReplyBytes);
        return result.WrittenSpan.ToArray();
    }
}

public sealed partial class PeerEndpoint : ISharpLinkSchemaPeer
{
    private PeerSession SchemaSession() => Snapshot().FirstOrDefault() ??
        throw new SharpLinkException(SharpLinkErrorCode.Unavailable, "No authorized session for discovery.");

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<SharpLinkSchemaEntry>> ListSchemasAsync(CancellationToken cancellationToken = default)
        => SchemaSession().ListSchemasAsync(cancellationToken);

    /// <inheritdoc />
    public ValueTask<SharpLinkSchemaDocument> GetSchemaAsync(long contractId, CancellationToken cancellationToken = default)
        => SchemaSession().GetSchemaAsync(contractId, cancellationToken);
}
