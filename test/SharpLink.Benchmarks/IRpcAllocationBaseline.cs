using System.Threading.Tasks;
using SharpLink.Sdk;

namespace SharpLink.Benchmarks;

[RpcContract]
public interface IRpcAllocationBaseline : IService
{
    // Unlike the existing allocation gate's Add, do not select the idempotent invocation path.
    [NonCancellable]
    ValueTask<int> AddAsync(int left, int right);
}
