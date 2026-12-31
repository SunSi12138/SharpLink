namespace SharpLink.Abstractions;

/// <summary>One live, explicitly published contract and its assembly identity on the selected peer.</summary>
/// <param name="ContractId">The signed 64-bit contract identifier.</param>
/// <param name="ContractName">The generated contract name, including its namespace.</param>
/// <param name="AssemblyHash">The fingerprint used to bind this version of the contract.</param>
public sealed record SharpLinkSchemaEntry(long ContractId, string ContractName, RpcHash128 AssemblyHash)
{
    /// <summary>Identifies the publishing Node. Empty for sources without a revisioned catalog.</summary>
    public Guid PublisherEpoch { get; init; }
    /// <summary>Node-local revision captured together with this authorized view.</summary>
    public long CatalogRevision { get; init; }
}

/// <summary>An unparsed, bounded schema from the same registration as its binding identity.</summary>
/// <param name="Entry">The contract identity observed when the document was read.</param>
/// <param name="Utf8Json">Generated UTF-8 JSON. Validate this untrusted data before interpreting it.</param>
public sealed record SharpLinkSchemaDocument(SharpLinkSchemaEntry Entry, ReadOnlyMemory<byte> Utf8Json);
