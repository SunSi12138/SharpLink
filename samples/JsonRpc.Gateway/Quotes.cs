using System.Runtime.CompilerServices;
using SharpLink.Abstractions;
using SharpLink.Sdk;

namespace JsonRpc.Gateway;

[RpcContract, SharpLinkDiscoverable]
public interface IQuotes : IService
{
    ValueTask<int> TotalAsync(int units, int cents, CancellationToken cancellationToken);

    ValueTask<QuoteReceipt> ReceiptAsync(long orderId, ulong quoteId, CancellationToken cancellationToken);

    IAsyncEnumerable<QuoteReceipt> ReviewAsync(QuoteReceipt receipt, CancellationToken cancellationToken,
        SharpLinkCallContextValue call = default);

    [Oneway, NonCancellable]
    ValueTask MarkAsync(int marker);

    ValueTask<int> WaitForMarkAsync(int marker, CancellationToken cancellationToken);
    IAsyncEnumerable<int> WatchAsync(int start, int count, CancellationToken cancellationToken);
    ValueTask<int> DiscountAsync(int subtotal, CancellationToken cancellationToken, SharpLinkCallContextValue call = default);
    ValueTask<int> WaitAsync(CancellationToken cancellationToken, SharpLinkCallContextValue call = default);
}

[RpcContract, SharpLinkDiscoverable]
public interface IQuoteClient : IService
{
    ValueTask<int> Discount(int subtotal, CancellationToken cancellationToken, SharpLinkParentDeadline parent = default);
    ValueTask<QuoteReceipt> Revise(QuoteReceipt receipt, CancellationToken cancellationToken,
        SharpLinkParentDeadline parent = default);
    ValueTask Ready(CancellationToken cancellationToken, SharpLinkParentDeadline parent = default);

    [Oneway, NonCancellable]
    ValueTask Accepted(int cents);
}

public sealed class QuoteReceipt
{
    [RpcMember(1)] public long OrderId { get; set; }
    [RpcMember(2)] public ulong QuoteId { get; set; }
}

[RpcService]
public sealed class Quotes : IQuotes
{
    public ISharpLinkPeerRegistry? Peers { get; init; }
    private int _marker;

    public ValueTask<int> TotalAsync(int units, int cents, CancellationToken cancellationToken)
    {
        if (units is < 1 or > 1000 || cents is < 0 or > 1_000_000)
            throw new SharpLinkException(SharpLinkErrorCode.InvalidArgument, "Invalid units or price.");
        return ValueTask.FromResult(units * cents);
    }

    public ValueTask<QuoteReceipt> ReceiptAsync(long orderId, ulong quoteId, CancellationToken cancellationToken)
        => ValueTask.FromResult(new QuoteReceipt { OrderId = orderId, QuoteId = quoteId });

    public async IAsyncEnumerable<QuoteReceipt> ReviewAsync(QuoteReceipt receipt,
        [EnumeratorCancellation] CancellationToken cancellationToken, SharpLinkCallContextValue call = default)
    {
        yield return receipt;
        yield return await Client(call).Revise(receipt, cancellationToken, call.ParentDeadline);
    }

    public ValueTask MarkAsync(int marker)
    {
        Volatile.Write(ref _marker, marker);
        return ValueTask.CompletedTask;
    }

    public async ValueTask<int> WaitForMarkAsync(int marker, CancellationToken cancellationToken)
    {
        // WebSocket requests may execute concurrently with an earlier notification.
        while (Volatile.Read(ref _marker) != marker)
            await Task.Delay(10, cancellationToken);
        return marker;
    }

    public async IAsyncEnumerable<int> WatchAsync(int start, int count,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (count is < 1 or > 100 || start < 0 || start > 1_000_000)
            throw new SharpLinkException(SharpLinkErrorCode.InvalidArgument, "Invalid quote range.");
        for (var i = 0; i < count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return start + i;
            await Task.Yield();
        }
    }

    public ValueTask<int> DiscountAsync(int subtotal, CancellationToken cancellationToken,
        SharpLinkCallContextValue call = default)
        => Client(call).Discount(subtotal, cancellationToken, call.ParentDeadline);

    public async ValueTask<int> WaitAsync(CancellationToken cancellationToken, SharpLinkCallContextValue call = default)
    {
        await Client(call).Ready(cancellationToken, call.ParentDeadline);
        await Task.Delay(Timeout.Infinite, cancellationToken);
        return 0;
    }

    private IQuoteClient Client(SharpLinkCallContextValue call)
    {
        if (call.SessionId is null || Peers is null ||
            !Peers.TryGetSessionById(call.SessionId, out var peer) || peer is null)
            throw new SharpLinkException(SharpLinkErrorCode.Unimplemented, "A connected peer is required.");
        return peer.GetProxy<IQuoteClient>();
    }
}
