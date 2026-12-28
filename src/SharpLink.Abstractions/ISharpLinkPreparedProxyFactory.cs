namespace SharpLink.Abstractions;

/// <summary>Creates a local generated service and its finite preparation handle without connecting.</summary>
/// <remarks>A wrapper may delegate to its owner's factory. It must never substitute a different client's prepared site.</remarks>
public interface ISharpLinkPreparedProxyFactory
{
    /// <summary>Creates the local service handle. Creating it does not imply a prepared or reachable remote route.</summary>
    RpcProxy<TContract> CreateProxy<TContract>(RpcProxyOptions? options = null) where TContract : IService;
}

internal static class PreparedClientCapabilities
{
    internal static ISharpLinkPreparedProxyFactory Proxy(object client)
        => client as ISharpLinkPreparedProxyFactory ??
           throw new NotSupportedException("This client does not support prepared RPC proxies.");
}
