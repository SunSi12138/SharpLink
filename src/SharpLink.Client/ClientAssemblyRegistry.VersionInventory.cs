namespace SharpLink.Client;

internal sealed partial class ClientAssemblyRegistry
{
    private const long StaticVersionPublication = 1;
    private readonly Guid _versionInventoryEpoch = Guid.NewGuid();

    // Use the next committed registry revision after the initial static publication.
    private long NextVersionPublication => _generation + 1 + StaticVersionPublication;

    internal WireVersionInventorySnapshot CaptureVersionInventory(VersionSessionAuthority authority, int capacity)
    {
        WireVersionInventoryEntry[] entries;
        long revision;
        lock (_gate)
        {
            revision = _generation;
            if (_shutdownStarted)
                return new(authority, _versionInventoryEpoch, revision, WireVersionInventoryStatus.Unavailable, []);
            var proxies = _proxyLookup.Capture();
            if (proxies.Count > capacity)
                return new(authority, _versionInventoryEpoch, revision, WireVersionInventoryStatus.CapacityExceeded, []);

            entries = new WireVersionInventoryEntry[proxies.Count];
            var i = 0;
            foreach (var registration in proxies.Values)
            {
                // Static assets are published together at client construction. Dynamic
                // generation identity belongs to the module, not a cloned proxy entry.
                var target = registration.Module is { } module
                    ? new VersionTarget(module.VersionRegistration, module.VersionPublication)
                    : new VersionTarget(_versionInventoryEpoch, StaticVersionPublication);
                entries[i++] = new(registration.Descriptor.ContractId,
                    registration.AssemblyFingerprint, target);
            }
        }
        Array.Sort(entries, static (left, right) => left.Contract.CompareTo(right.Contract));
        return new(authority, _versionInventoryEpoch, revision, WireVersionInventoryStatus.Current, entries);
    }
}
