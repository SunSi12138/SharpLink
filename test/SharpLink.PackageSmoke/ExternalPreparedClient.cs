using System.Reflection;
using SharpLink.Abstractions;
using SharpLink.Sdk;

namespace SharpLink.PackageSmoke;

// This project consumes the packages, without InternalsVisibleTo. In particular it cannot issue an
// RpcLocalContract or construct an RpcProxy itself. A wrapping client must delegate to a real owner.
internal static class ExternalPreparedClient
{
    internal static RpcProxy<T> Create<T>(ISharpLinkClient owner) where T : IService
    {
        ISharpLinkClient standalone = new Client(owner);
        if (standalone is ISharpLinkPreparedProxyFactory or ISharpLinkLocalContractBinding)
            throw new InvalidOperationException("A basic external client must not advertise prepared capabilities.");
        ExpectUnsupported(() => standalone.CreateProxy<T>());
        ExpectUnsupported(() => standalone.GetProxy<T>());
        ExpectUnsupported(() => _ = standalone.RuntimeContext);
        ExpectUnsupported(() => standalone.GetLocalContract<T>());

        ISharpLinkClient wrapper = new Prepared(owner);
        var local = wrapper.GetLocalContract<T>();
        ExpectUnsupported(() => standalone.CreateContractChannel(local));
        var channel = wrapper.CreateContractChannel(local);
        if (!ReferenceEquals(wrapper.RuntimeContext, owner.RuntimeContext) ||
            !ReferenceEquals(wrapper.RuntimeContext, channel.RuntimeContext))
            throw new InvalidOperationException("External binding lost its issuing owner's runtime.");
        return wrapper.CreateProxy<T>(); // The caller prepares this exact proxy and verifies a real RPC.
    }

    private static void ExpectUnsupported(Action action)
    {
        try { action(); }
        catch (NotSupportedException) { return; }
        throw new InvalidOperationException("A basic external client unexpectedly provided a prepared capability.");
    }

    private class Client(ISharpLinkClient owner) : ISharpLinkClient
    {
        protected ISharpLinkClient Owner { get; } = owner;

        public SharpLinkClientLifecycleState LifecycleState => Owner.LifecycleState;
        public SharpLinkReadinessState Readiness => Owner.Readiness;
        public SharpLinkClusterState ClusterState => Owner.ClusterState;
        public ValueTask StartAsync(CancellationToken token = default) => Owner.StartAsync(token);
        public ValueTask ConnectAsync(CancellationToken token = default) => Owner.ConnectAsync(token);
        public ValueTask WaitForReadyAsync(CancellationToken token = default) => Owner.WaitForReadyAsync(token);
        public Task WaitForShutdownAsync(CancellationToken token = default) => Owner.WaitForShutdownAsync(token);
        public ValueTask StopAsync(CancellationToken token = default) => Owner.StopAsync(token);
        public ValueTask<SharpLinkHealthCheckResult> CheckHealthAsync(CancellationToken token = default) =>
            Owner.CheckHealthAsync(token);
        public SharpLinkAssemblyRegistrationResult RegisterAssembly(Assembly assembly) =>
            Owner.RegisterAssembly(assembly);
        public ValueTask<SharpLinkAssemblyUnregisterResult> UnregisterAssemblyAsync(
            Assembly assembly, TimeSpan timeout, CancellationToken token = default) =>
            Owner.UnregisterAssemblyAsync(assembly, timeout, token);
        public ValueTask<SharpLinkAssemblyReplacementResult> ReplaceAssemblyAsync(
            Assembly previous, Assembly next, TimeSpan timeout, CancellationToken token = default) =>
            Owner.ReplaceAssemblyAsync(previous, next, timeout, token);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask; // Does not own the wrapped client.
    }

    private sealed class Prepared(ISharpLinkClient owner) : Client(owner),
        ISharpLinkPreparedProxyFactory, ISharpLinkLocalContractBinding
    {
        RpcProxy<T> ISharpLinkPreparedProxyFactory.CreateProxy<T>(RpcProxyOptions? options) =>
            Owner.CreateProxy<T>(options);
        IRpcRuntimeContext ISharpLinkLocalContractBinding.RuntimeContext => Owner.RuntimeContext;
        RpcLocalContract ISharpLinkLocalContractBinding.GetLocalContract<T>() => Owner.GetLocalContract<T>();
        RpcLocalContract ISharpLinkLocalContractBinding.GetLocalContract(Assembly assembly, long id) =>
            Owner.GetLocalContract(assembly, id);
        IRpcContractChannel ISharpLinkLocalContractBinding.CreateContractChannel(
            RpcLocalContract local, RpcProxyOptions? options) => Owner.CreateContractChannel(local, options);
    }
}
