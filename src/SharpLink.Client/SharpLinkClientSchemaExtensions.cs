namespace SharpLink.Client;

/// <summary>Reads opt-in schema documents over an existing authenticated SharpLink connection.</summary>
public static class SharpLinkClientSchemaExtensions
{
    /// <summary>Lists the exposed contracts on the client's single Ready connection.</summary>
    public static ValueTask<IReadOnlyList<SharpLinkSchemaEntry>> ListSchemasAsync(this ISharpLinkClient client,
        CancellationToken cancellationToken = default)
        => ListCoreAsync(client, null, cancellationToken);

    /// <summary>Lists the exposed contracts on one selected physical connection.</summary>
    public static ValueTask<IReadOnlyList<SharpLinkSchemaEntry>> ListSchemasAsync(this ISharpLinkClient client,
        SharpLinkVersionConnection connection, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        return ListCoreAsync(client, connection, cancellationToken);
    }

    /// <summary>Gets the current generated document and binding identity on the single Ready connection.</summary>
    public static ValueTask<SharpLinkSchemaDocument> GetSchemaAsync(this ISharpLinkClient client, long contractId,
        CancellationToken cancellationToken = default)
        => GetCoreAsync(client, null, contractId, cancellationToken);

    /// <summary>Gets the current generated document on one selected physical connection.</summary>
    public static ValueTask<SharpLinkSchemaDocument> GetSchemaAsync(this ISharpLinkClient client,
        SharpLinkVersionConnection connection, long contractId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        return GetCoreAsync(client, connection, contractId, cancellationToken);
    }

    private static async ValueTask<IReadOnlyList<SharpLinkSchemaEntry>> ListCoreAsync(ISharpLinkClient client,
        SharpLinkVersionConnection? connection, CancellationToken ct)
    {
        var result = await BuiltIn(client).ReadSchemaInventoryAsync(connection, 0, ct).ConfigureAwait(false);
        return Array.AsReadOnly(result.Entries);
    }

    private static async ValueTask<SharpLinkSchemaDocument> GetCoreAsync(ISharpLinkClient client,
        SharpLinkVersionConnection? connection, long contractId, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfZero(contractId);
        var result = await BuiltIn(client).ReadSchemaInventoryAsync(connection, contractId, ct).ConfigureAwait(false);
        return new SharpLinkSchemaDocument(result.Entries[0], result.Document);
    }

    private static SharpLinkClient BuiltIn(ISharpLinkClient client)
    {
        ArgumentNullException.ThrowIfNull(client);
        return client as SharpLinkClient
            ?? throw new NotSupportedException("This client does not support peer schema discovery.");
    }
}

internal sealed partial class SharpLinkClient
{
    internal async ValueTask<SchemaInventoryResult> ReadSchemaInventoryAsync(SharpLinkVersionConnection? selector,
        long contract, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var connection = selector is null ? RequireSingleVersionConnection() : RequireVersionConnection(selector);
        var result = await connection.Session.QuerySchemaAsync(contract, ct).ConfigureAwait(false);
        if (!IsPreparationConnectionCurrent(connection))
            throw PreparedBindingSite.Unavailable();
        return result;
    }
}
