using System.Runtime.CompilerServices;
using SharpLink.Abstractions;
using SharpLink.Sdk;

namespace JsonRpc.Gateway;

[RpcContract, SharpLinkDiscoverable]
public interface IPriceBook : IService
{
    IAsyncEnumerable<int> Totals(IAsyncEnumerable<int> units, CancellationToken cancellationToken);
    ValueTask PublishAsync(CancellationToken cancellationToken);
}

[RpcService]
public sealed class PriceBook(int cents) : IPriceBook
{
    internal Func<CancellationToken, ValueTask>? Publish { get; set; }

    public async IAsyncEnumerable<int> Totals(IAsyncEnumerable<int> units,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var count in units.WithCancellation(cancellationToken))
            yield return checked(count * cents);
    }

    public ValueTask PublishAsync(CancellationToken cancellationToken)
        => Publish?.Invoke(cancellationToken)
            ?? throw new SharpLinkException(SharpLinkErrorCode.FailedPrecondition, "Already published.");
}
