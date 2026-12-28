namespace SharpLink.Client;

public sealed partial class SharpLinkClientBuilder
{
    // Skip the process-wide generated catalog for tools that exclusively use discovered contracts.
    internal ISharpLinkClient BuildSchemaOnly() => Materialize(CompileForBuild(FixedGeneratedManifestSource.Empty));
}

internal sealed partial class SharpLinkClient
{
    // Never registered in the local assembly registry. This marker is private so it cannot
    // alias the contract type of a generated proxy, including a collectible one.
    private sealed class DiscoveredContract
    {
        private static readonly ConditionalWeakTable<SharpLinkClient, DiscoveredContract> Clients = new();
        private readonly Dictionary<(long Id, RpcHash128 Hash), WeakReference<ContractPreparation>> _sites = [];

        // Separate views of a contract must join the same Bind, otherwise one could retire
        // the other's live receipt. Keep only the route state shared, never the method table.
        internal static ContractPreparation Acquire(SharpLinkClient client, long id, RpcHash128 hash)
        {
            foreach (var local in client._proxies.Capture().Values)
                if (local.Module is null && local.Descriptor.ContractId == id && local.AssemblyFingerprint == hash)
                    return local.ContractPreparationState.Get();

            var sites = Clients.GetValue(client, static _ => new DiscoveredContract())._sites;
            lock (sites)
            {
                var key = (id, hash);
                if (sites.TryGetValue(key, out var weak) && weak.TryGetTarget(out var existing))
                    return existing;
                foreach (var item in sites)
                    if (!item.Value.TryGetTarget(out _))
                        sites.Remove(item.Key);
                var preparation = new ContractPreparation();
                sites[key] = new(preparation);
                return preparation;
            }
        }
    }

    internal IRpcContractChannel CreateSchemaChannel(string name, long contractId, RpcHash128 assemblyHash,
        IReadOnlyList<SharpLinkGeneratedMethodDescriptor> methods)
    {
        EnsurePreparedFactoryAvailable();
        if (assemblyHash.IsEmpty)
            throw new SharpLinkException(SharpLinkErrorCode.FailedPrecondition, "Discovery requires an assembly fingerprint.");

        var descriptor = new SharpLinkGeneratedContractDescriptor(
            typeof(DiscoveredContract), name, contractId, assemblyHash.ToString(), methods,
            static (_, _) => throw new NotSupportedException("The discovered contract has no local proxy."),
            static _ => throw new NotSupportedException("The discovered contract has no local stub."));
        var registration = new ClientProxyRegistration(descriptor, null, RuntimeContext.Codecs, assemblyHash);
        return new PreparedContractSite(this, registration, null, DiscoveredContract.Acquire(this, contractId, assemblyHash),
            requireExplicitPreparation: false);
    }
}
