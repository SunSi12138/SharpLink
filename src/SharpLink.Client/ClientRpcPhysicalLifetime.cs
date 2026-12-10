namespace SharpLink.Client;

// One physical owner count for the caller and any work left running after
// its logical result. Module resources belong only to dynamic owners.
internal abstract class ClientRpcPhysicalLifetime(bool hasModuleLease) : IDisposable
{
    private int _owners = 1;

    internal bool HasModuleLease { get; } = hasModuleLease;

    internal bool TryRetain()
    {
        var owners = Volatile.Read(ref _owners);
        while (owners > 0)
        {
            var observed = Interlocked.CompareExchange(ref _owners, checked(owners + 1), owners);
            if (observed == owners)
                return true;
            owners = observed;
        }
        return false;
    }

    public void Dispose()
    {
        if (Interlocked.Decrement(ref _owners) == 0)
            ReleaseOwnedResources();
    }

    protected abstract void ReleaseOwnedResources();
}

internal sealed class ClientRpcModuleLifetime(
    SharpLinkDynamicModuleLease lease, CancellationTokenSource? linked,
    SharpLinkClientStreamModuleLeaseOwner? input) : ClientRpcPhysicalLifetime(lease.IsAcquired)
{
    private ClientRpcModuleResources _resources = new(lease, linked, input);

    protected override void ReleaseOwnedResources() => _resources.Release();
}

// Embedded in the existing dynamic lifetime, not allocated as a second owner.
internal struct ClientRpcModuleResources(
    SharpLinkDynamicModuleLease lease, CancellationTokenSource? linked,
    SharpLinkClientStreamModuleLeaseOwner? input)
{
    private SharpLinkDynamicModuleLease _lease = lease;
    private CancellationTokenSource? _linked = linked;
    private SharpLinkClientStreamModuleLeaseOwner? _input = input;

    internal void Release()
    {
        var owned = this;
        this = default;
        Release(owned._lease, owned._linked, owned._input);
    }

    internal static void Release(SharpLinkDynamicModuleLease lease, CancellationTokenSource? linked,
        SharpLinkClientStreamModuleLeaseOwner? input)
    {
        try { input?.Dispose(); }
        finally
        {
            try { linked?.Dispose(); }
            finally { lease.Dispose(); }
        }
    }
}
