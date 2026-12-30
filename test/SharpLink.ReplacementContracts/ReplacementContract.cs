using SharpLink.Sdk;

namespace SharpLink.DynamicPlugin;

// A real generated second assembly identity: the original contract's ID is retained while
// adding a contract changes the owning RPC assembly hash. No injected fake hash is involved.
[RpcContract]
public interface IReplacementIdentityProbe : IService
{
    ValueTask<int> ProbeAsync(int value, CancellationToken cancellationToken);
}

// Only this revision declares the extra method. The original client requests a subset.
public partial interface IDynamicPluginService
{
    ValueTask<int> AddedAsync(int value, CancellationToken cancellationToken);
}

public partial interface IRetiredConnectionService
{
    ValueTask<int> AddedAsync(int value, CancellationToken cancellationToken);
}
