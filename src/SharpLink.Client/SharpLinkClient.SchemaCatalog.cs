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
}
