using SharpLink.Abstractions;
using SharpLink.Sdk;

namespace SharpLink.ReferenceRooting.PackageContracts;

[RpcContract, SharpLinkDiscoverable]
public interface IReferencedPackageService : IService
{
    [NonCancellable]
    ValueTask<string> IdentifyAsync(int value);

    [Oneway]
    ValueTask NotifyAsync(int value, CancellationToken token);

    IAsyncEnumerable<int> FollowAsync(int offset, CancellationToken token);
    ValueTask<int> SumAsync(IAsyncEnumerable<int> values, CancellationToken token);
    IAsyncEnumerable<int> DoubleAsync(IAsyncEnumerable<int> values, CancellationToken token);

    ValueTask<int> MergeAsync(IAsyncEnumerable<int> left, int[]? weights, IAsyncEnumerable<int> right,
        CancellationToken token, SharpLinkCallContextValue context = default);

    IAsyncEnumerable<int> SplitAsync(IAsyncEnumerable<int> left, int[]? weights, IAsyncEnumerable<int> right,
        CancellationToken token, SharpLinkCallContextValue context = default);
}
