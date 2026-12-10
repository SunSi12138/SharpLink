using System.Runtime.CompilerServices;
using SharpLink.Abstractions;
using SharpLink.Sdk;

namespace SharpLink.CodecPublicationDrainProvider;

[RpcContract]
public interface ILeaseDuplexProbe : IService
{
    [RpcTypedInterception]
    [SharpLink.Sdk.Timeout(12)]
    IAsyncEnumerable<FeedReading> ExchangeAsync(
        IAsyncEnumerable<FeedReading> input, CancellationToken cancellationToken);
}

[RpcService]
public sealed class LeaseDuplexProbe : ILeaseDuplexProbe
{
    public async IAsyncEnumerable<FeedReading> ExchangeAsync(
        IAsyncEnumerable<FeedReading> input, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var reading in input.WithCancellation(cancellationToken).ConfigureAwait(false))
            yield return new(reading.Value * 2);
    }
}
