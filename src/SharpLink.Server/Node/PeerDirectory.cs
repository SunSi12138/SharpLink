namespace SharpLink;

/// <summary>Provides active sessions and identity based targets on one node.</summary>
public sealed class PeerDirectory
{
    private readonly SharpLinkNode _node;
    internal PeerDirectory(SharpLinkNode node) => _node = node;
    /// <summary>Gets an instantaneous snapshot of eligible sessions.</summary>
    public IReadOnlyList<PeerSession> Sessions => _node.Snapshot();
    /// <summary>Creates a logical target restricted to the exact subject and tenant.</summary>
    public PeerEndpoint GetEndpoint(string peerId, string? tenantId = null, string? requiredScope = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(peerId);
        return new(_node, peerId, tenantId, requiredScope);
    }
}

/// <summary>Selects among eligible sessions of an authenticated peer.</summary>
public sealed partial class PeerEndpoint : IPeerEndpoint
{
    private readonly SharpLinkNode _node;
    internal PeerEndpoint(SharpLinkNode node, string peerId, string? tenantId, string? requiredScope)
        => (_node, PeerId, TenantId, RequiredScope) = (node, peerId, tenantId, requiredScope);
    /// <summary>Gets the authenticated remote subject.</summary>
    public string PeerId { get; }
    /// <summary>Gets the exact required tenant.</summary>
    public string? TenantId { get; }
    /// <summary>Gets the scope required for selection.</summary>
    public string? RequiredScope { get; }
    internal PeerSession[] Snapshot()
    {
        // The node returns a fresh array. Compact it in place without
        // caching a previous decision about tenant, scope or direction.
        var sessions = _node.Snapshot();
        int eligible = 0;
        foreach (var session in sessions)
            if (session.CanInvoke && session.PeerId == PeerId && session.Authentication?.TenantId == TenantId &&
                (RequiredScope == null || session.Authentication?.HasScope(RequiredScope) == true))
                sessions[eligible++] = session;
        return eligible == sessions.Length ? sessions : sessions[..eligible];
    }

    /// <summary>Selects an eligible session if available.</summary>
    public bool TryGetSession(out IPeerSession? session)
    {
        session = Snapshot().FirstOrDefault();
        return session != null;
    }

    /// <summary>Creates the default generated proxy without sending a request.</summary>
    public T GetProxy<T>() where T : IService => CreateProxy<T>().Service;
    /// <summary>Creates a generated proxy and a handle for explicit preparation.</summary>
    public RpcProxy<T> CreateProxy<T>(RpcProxyOptions? options = null) where T : IService
        => PeerChannel.Create<T>(_node, Snapshot, options);
    /// <summary>Creates a proxy whose bindings use the requested generation selection on every eligible session.</summary>
    public RpcProxy<T> CreateRoutedProxy<T>(RpcGenerationSelection selection, RpcProxyOptions? options = null) where T : IService
    {
        ArgumentNullException.ThrowIfNull(selection);
        return PeerChannel.Create<T>(_node, Snapshot, options, selection: selection);
    }
    /// <summary>Creates a channel bound to the supplied schema owner and method signatures.</summary>
    public IRpcContractChannel CreateSchemaChannel(SharpLinkSchemaEntry entry, IReadOnlyList<SharpLinkGeneratedMethodDescriptor> methods)
        => new PeerChannel(_node, Snapshot, new(entry.ContractId, entry.AssemblyHash, methods.ToArray()), null);
}
