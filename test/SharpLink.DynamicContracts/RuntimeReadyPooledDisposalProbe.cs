using SharpLink.Abstractions;
using SharpLink.Sdk;

namespace SharpLink.DynamicPlugin;

[RpcContract]
public interface IRuntimeReadyPooledDisposalProbe : IService
{
    ValueTask AcknowledgeAsync(CancellationToken cancellationToken);
    ValueTask<int> PayloadAsync(CancellationToken cancellationToken);
}