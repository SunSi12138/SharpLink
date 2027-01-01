using System.Runtime.CompilerServices;
using SharpLink.Abstractions;
using SharpLink.Sdk;

namespace JsonRpc.Gateway;

[RpcContract, SharpLinkDiscoverable]
public interface IMath : IService
{
    IAsyncEnumerable<int> Double(IAsyncEnumerable<int> x, CancellationToken cancellationToken);
    ValueTask<int> Sum(IAsyncEnumerable<int> x, IAsyncEnumerable<int> y, CancellationToken cancellationToken);
    ValueTask<int> Reverse(CancellationToken cancellationToken, SharpLinkCallContextValue call = default);
    ValueTask<int> ReversePair(CancellationToken cancellationToken, SharpLinkCallContextValue call = default);
    ValueTask<int> ReverseSum(CancellationToken cancellationToken, SharpLinkCallContextValue call = default);
}

[RpcService]
public sealed class StreamingMath : IMath
{
    public ISharpLinkPeerRegistry? Peers { get; init; }

    public async IAsyncEnumerable<int> Double(IAsyncEnumerable<int> x,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var value in x.WithCancellation(cancellationToken)) yield return checked(value * 2);
    }

    public async ValueTask<int> Sum(IAsyncEnumerable<int> x, IAsyncEnumerable<int> y, CancellationToken cancellationToken)
    {
        var total = 0;
        await foreach (var value in x.WithCancellation(cancellationToken)) total = checked(total + value);
        await foreach (var value in y.WithCancellation(cancellationToken)) total = checked(total + value);
        return total;
    }

    public ValueTask<int> Reverse(CancellationToken cancellationToken, SharpLinkCallContextValue call = default)
        => ReverseAsync(Values(3), cancellationToken, call);

    public ValueTask<int> ReversePair(CancellationToken cancellationToken, SharpLinkCallContextValue call = default)
        => ReverseAsync(Values(3, 4), cancellationToken, call);

    public ValueTask<int> ReverseSum(CancellationToken cancellationToken, SharpLinkCallContextValue call = default)
        => Client(call).Sum(Values(12, 8), Values(22), cancellationToken);

    private async ValueTask<int> ReverseAsync(IAsyncEnumerable<int> values, CancellationToken cancellationToken,
        SharpLinkCallContextValue call)
    {
        var total = 0;
        await foreach (var item in Client(call).Double(values, cancellationToken))
            total = checked(total + item);
        return total;
    }

    private static async IAsyncEnumerable<int> Values(params int[] values)
    {
        await Task.Yield();
        foreach (var value in values) yield return value;
    }

    private IMath Client(SharpLinkCallContextValue call)
    {
        if (call.SessionId is null || Peers is null ||
            !Peers.TryGetSessionById(call.SessionId, out var peer) || peer is null)
            throw new SharpLinkException(SharpLinkErrorCode.Unimplemented, "A connected peer is required.");
        return peer.GetProxy<IMath>();
    }
}
