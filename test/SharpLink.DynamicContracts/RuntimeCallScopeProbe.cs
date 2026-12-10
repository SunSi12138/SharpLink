using SharpLink.Abstractions;
using SharpLink.Sdk;

namespace SharpLink.DynamicPlugin;

[RpcContract]
public interface IRuntimeCallScopeProbe : IService
{
    [NonCancellable]
    ValueTask<int> JoinAsync();
}
