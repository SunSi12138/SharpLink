using System.Runtime.CompilerServices;
using System.Text;
using SharpLink.Abstractions;
using SharpLink.Interop.JsonRpc;
using SharpLink.Sdk;

namespace JsonRpc.Gateway;

[RpcContract, SharpLinkDiscoverable]
public interface IQuotes : IService
{
    ValueTask<int> TotalAsync(int units, int cents, CancellationToken cancellationToken);

    [Oneway, NonCancellable]
    ValueTask MarkAsync(int marker);

    ValueTask<int> WaitForMarkAsync(int marker, CancellationToken cancellationToken);
    IAsyncEnumerable<int> WatchAsync(int start, int count, CancellationToken cancellationToken);
    ValueTask<int> DiscountAsync(int subtotal, CancellationToken cancellationToken);
    ValueTask<int> WaitAsync(CancellationToken cancellationToken);
}

[RpcService]
public sealed class Quotes : IQuotes
{
    private int _marker;

    public ValueTask<int> TotalAsync(int units, int cents, CancellationToken cancellationToken)
    {
        if (units is < 1 or > 1000 || cents is < 0 or > 1_000_000)
            throw new SharpLinkException(SharpLinkErrorCode.InvalidArgument, "Invalid units or price.");
        return ValueTask.FromResult(units * cents);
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

    public async ValueTask<int> DiscountAsync(int subtotal, CancellationToken cancellationToken)
    {
        var json = FormattableString.Invariant($"{{\"subtotal\":{subtotal}}}");
        var result = await JsonRpcPeer.Current.InvokeAsync(
            "Client.Discount", Encoding.UTF8.GetBytes(json), cancellationToken);
        return result.GetInt32();
    }

    public async ValueTask<int> WaitAsync(CancellationToken cancellationToken)
    {
        // The callback lets the client cancel a known in-flight request.
        await JsonRpcPeer.Current.InvokeAsync("Client.Ready", "{}"u8.ToArray(), cancellationToken);
        await Task.Delay(Timeout.Infinite, cancellationToken);
        return 0;
    }
}
