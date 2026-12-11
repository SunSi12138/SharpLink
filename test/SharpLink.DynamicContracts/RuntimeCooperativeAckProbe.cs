using SharpLink.Abstractions;
using SharpLink.Sdk;

namespace SharpLink.DynamicPlugin;

[RpcContract]
public interface IRuntimeCooperativeAckProbe : IService
{
    ValueTask AcknowledgeAsync(bool inline, CancellationToken cancellationToken);
}
