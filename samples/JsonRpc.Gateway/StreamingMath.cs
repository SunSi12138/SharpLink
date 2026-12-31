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

    public async ValueTask<int> Reverse(CancellationToken cancellationToken, SharpLinkCallContextValue call = default)
    {
        if (call.SessionId is null || Peers is null ||
            !Peers.TryGetSessionById(call.SessionId, out var peer) || peer is null)
            throw new SharpLinkException(SharpLinkErrorCode.Unimplemented, "A connected peer is required.");
        var total = 0;
        await foreach (var item in peer.GetProxy<IMath>().Double(One(), cancellationToken))
            total = checked(total + item);
        return total;

        static async IAsyncEnumerable<int> One()
        {
            await Task.Yield();
            yield return 3;
        }
    }
}
