using SharpLink.Sdk;

namespace SharpLink.DynamicPlugin;

[RpcContract, SharpLink.Abstractions.SharpLinkDiscoverable]
public interface IRetiredConnectionService : IService
{
    // The original returns Int32. Name and parameter types retain the same method ID.
    ValueTask<long> TouchAsync(int value, CancellationToken cancellationToken);
}
