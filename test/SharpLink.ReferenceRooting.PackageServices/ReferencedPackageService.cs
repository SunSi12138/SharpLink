using System.Runtime.CompilerServices;
using SharpLink.Abstractions;
using SharpLink.ReferenceRooting.PackageContracts;
using SharpLink.Sdk;

namespace SharpLink.ReferenceRooting.PackageServices;

[RpcService]
internal sealed class ReferencedPackageService : IReferencedPackageService
{
    public ReferencedPackageService()
    {
    }

    public ValueTask<string> IdentifyAsync(int value)
        => ValueTask.FromResult($"package-service:{value + 1}");

    private static readonly TaskCompletionSource<int> Notification =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public ValueTask NotifyAsync(int value, CancellationToken token)
    {
        Notification.SetResult(value);
        return ValueTask.CompletedTask;
    }

    public async IAsyncEnumerable<int> FollowAsync(int offset, [EnumeratorCancellation] CancellationToken token)
    {
        yield return await Notification.Task.WaitAsync(token);
        yield return offset;
    }

    public async ValueTask<int> SumAsync(IAsyncEnumerable<int> values, CancellationToken token)
    {
        var sum = 0;
        await foreach (var value in values.WithCancellation(token))
            sum += value;
        return sum;
    }

    public async IAsyncEnumerable<int> DoubleAsync(IAsyncEnumerable<int> values,
        [EnumeratorCancellation] CancellationToken token)
    {
        await foreach (var value in values.WithCancellation(token))
            yield return value * 2;
    }

    public async ValueTask<int> MergeAsync(IAsyncEnumerable<int> left, int[]? weights, IAsyncEnumerable<int> right,
        CancellationToken token, SharpLinkCallContextValue context = default)
    {
        var total = 0;
        await foreach (var item in SplitAsync(left, weights, right, token, context))
            total += item;
        return total;
    }

    public async IAsyncEnumerable<int> SplitAsync(IAsyncEnumerable<int> left, int[]? weights, IAsyncEnumerable<int> right,
        [EnumeratorCancellation] CancellationToken token, SharpLinkCallContextValue context = default)
    {
        if (string.IsNullOrEmpty(context.SessionId) || !token.CanBeCanceled)
            throw new InvalidOperationException("Missing injected call facts.");
        yield return await SumAsync(left, token) * (weights?[0] ?? 10);
        yield return await SumAsync(right, token) * (weights?[1] ?? 1);
    }
}
