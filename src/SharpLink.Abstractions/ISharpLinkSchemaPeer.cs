namespace SharpLink.Abstractions;

/// <summary>Authorized discovery and strict, session-local binding for a dynamic client.</summary>
public interface ISharpLinkSchemaPeer
{
    /// <summary>Lists only the schemas visible to this caller.</summary>
    ValueTask<IReadOnlyList<SharpLinkSchemaEntry>> ListSchemasAsync(CancellationToken cancellationToken = default);

    /// <summary>Returns the visible schema and its current owner fingerprint.</summary>
    ValueTask<SharpLinkSchemaDocument> GetSchemaAsync(long contractId, CancellationToken cancellationToken = default);

    /// <summary>Creates a channel which must recheck the exact owner and granted methods on each new session.</summary>
    IRpcContractChannel CreateSchemaChannel(SharpLinkSchemaEntry entry, IReadOnlyList<SharpLinkGeneratedMethodDescriptor> methods);
}
