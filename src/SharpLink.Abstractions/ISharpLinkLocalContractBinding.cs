using System.Reflection;

namespace SharpLink.Abstractions.Generated;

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

/// <summary>Provides manual contract access for clients implementing <see cref="ISharpLinkLocalContractBinding"/>.</summary>
/// <remarks>Ordinary callers can use <c>GetProxy</c> or <c>CreateProxy</c> without this capability.</remarks>
public static class SharpLinkClientBindingExtensions
{
    extension(ISharpLinkClient client)
    {
        /// <summary>Gets the runtime context used by this client and its contract channels.</summary>
        public IRpcRuntimeContext RuntimeContext => Binding(client).RuntimeContext;

        /// <summary>Captures the current local registration of the specified generated contract.</summary>
        public RpcLocalContract GetLocalContract<TContract>() where TContract : IService
            => Binding(client).GetLocalContract<TContract>();

        /// <summary>Captures the contract belonging to this exact registered assembly instance.</summary>
        public RpcLocalContract GetLocalContract(Assembly registeredAssembly, long contractId)
            => Binding(client).GetLocalContract(registeredAssembly, contractId);

        /// <summary>Creates a channel for a registration issued by this owner without preparing a remote route.</summary>
        public IRpcContractChannel CreateContractChannel(RpcLocalContract local, RpcProxyOptions? options = null)
            => Binding(client).CreateContractChannel(local, options);
    }

    private static ISharpLinkLocalContractBinding Binding(ISharpLinkClient client)
    {
        ArgumentNullException.ThrowIfNull(client);
        return client as ISharpLinkLocalContractBinding ??
            throw new NotSupportedException("This client does not expose owner-bound local contract binding.");
    }
}
