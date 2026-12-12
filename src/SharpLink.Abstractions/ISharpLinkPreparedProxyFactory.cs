using System.Reflection;

namespace SharpLink.Abstractions;

/// <summary>Creates a local generated service and its finite preparation handle without connecting.</summary>
/// <remarks>A wrapper may delegate to its owner's factory. It must never substitute a different client's prepared site.</remarks>
public interface ISharpLinkPreparedProxyFactory
{
    /// <summary>Creates the local service handle. Creating it does not imply a prepared or reachable remote route.</summary>
    RpcProxy<TContract> CreateProxy<TContract>(RpcProxyOptions? options = null) where TContract : IService;
}

/// <summary>Accesses one client's typed runtime and its owner-bound local contract handles.</summary>
/// <remarks>Handles obtained from this provider must be returned to the same issuing owner.</remarks>
public interface ISharpLinkLocalContractBinding
{
    /// <summary>Gets the owner's runtime context used by its channels.</summary>
    IRpcRuntimeContext RuntimeContext { get; }

    /// <summary>Captures the current local registration for the generated contract.</summary>
    RpcLocalContract GetLocalContract<TContract>() where TContract : IService;

    /// <summary>Captures a local registration by exact registered assembly instance and wire contract id.</summary>
    RpcLocalContract GetLocalContract(Assembly registeredAssembly, long contractId);

    /// <summary>Creates the manual channel bound to the supplied registration, without connecting or preparing it.</summary>
    IRpcContractChannel CreateContractChannel(RpcLocalContract local, RpcProxyOptions? options = null);
}

internal static class PreparedClientCapabilities
{
    internal static ISharpLinkPreparedProxyFactory Proxy(object client)
        => client as ISharpLinkPreparedProxyFactory ??
           throw new NotSupportedException("This client does not support prepared RPC proxies.");

    internal static ISharpLinkLocalContractBinding Binding(ISharpLinkClient client)
        => client as ISharpLinkLocalContractBinding ??
           throw new NotSupportedException("This client does not expose owner-bound local contract binding.");
}
