using System.Net;
using System.Security.Cryptography;
using SchemaModes;
using SharpLink.Abstractions;
using SharpLink.Schema;
using SharpLink;

var store = new Store();
await using var server = SharpLinkNode.CreateBuilder()
    .ListenTcp("store", IPAddress.Loopback, 0)
    .AllowDiscovery("store")
    .Authenticate("store", SharpLinkAuthenticator.CreateServer(static (request, _) =>
        ValueTask.FromResult(CryptographicOperations.FixedTimeEquals(request.Payload.Span, Connection.Token)
            ? SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext("reader", scopes: ["schema.read"]))
            : SharpLinkAuthenticationResult.Reject())))
    .Build();
await using var service = await server.CreateServiceAsync<IStore>(store, Expose.On("store").RequireScope("schema.read"));
await server.StartAsync();
var port = ((IPEndPoint)server.GetLocalEndPoint("store")!).Port;

await Typed.CallAsync(port);
Console.WriteLine($"Handwritten baseline passed with owner {Typed.Fingerprint}.");
var local = SharpLinkSchemaCodec.Decode(SharpLinkGeneratedSchemas.Get<IStore>());
File.WriteAllBytes("local.json", SharpLinkSchemaCodec.Encode(local));
File.WriteAllLines("ready.tmp", new[] { port.ToString(), Typed.Fingerprint });
File.Move("ready.tmp", "ready");
if (Console.ReadLine() != "verify") throw new InvalidOperationException("Clients did not finish.");
await store.VerifyAsync();

internal sealed class Store : IStore
{
    private int _tiny, _order, _bulk, _product, _combined, _probes, _cancelled;
    private readonly TaskCompletionSource _stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public async IAsyncEnumerable<int> CombineAsync(IAsyncEnumerable<int> left, IAsyncEnumerable<int> right,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _combined);
        await foreach (var value in left.WithCancellation(cancellationToken)) yield return value;
        await foreach (var value in right.WithCancellation(cancellationToken)) yield return value;
    }

    public async IAsyncEnumerable<int> ProbeAsync(bool fail, IAsyncEnumerable<int> left, IAsyncEnumerable<int> right,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _probes);
        // Request exactly one item from each slot. Both upload producers still have
        // unread input and need another grant to resume when the call terminates.
        await using var a = left.GetAsyncEnumerator(cancellationToken);
        await using var b = right.GetAsyncEnumerator(cancellationToken);
        if (!await a.MoveNextAsync() || !await b.MoveNextAsync())
            throw new InvalidDataException("Both probe inputs require a prefix.");
        try
        {
            yield return a.Current;
            yield return b.Current;
            if (fail) throw new SharpLinkException(SharpLinkErrorCode.DataLoss, "private probe failure");
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }
        finally
        {
            if (!fail && cancellationToken.IsCancellationRequested && Interlocked.Increment(ref _cancelled) == 2)
                _stopped.TrySetResult();
        }
    }

    public ValueTask<TinyDto> TinyAsync(TinyDto value)
    {
        Interlocked.Increment(ref _tiny);
        value.Timestamp++;
        return ValueTask.FromResult(value);
    }

    public ValueTask<OrderDto> OrderAsync(OrderDto value)
    {
        Interlocked.Increment(ref _order);
        value.ShipTo.City += "!";
        value.Items.Reverse();
        return ValueTask.FromResult(value);
    }

    public ValueTask<BulkDto> BulkAsync(BulkDto value)
    {
        Interlocked.Increment(ref _bulk);
        value.Info.Revision++;
        Array.Reverse(value.Payload);
        return ValueTask.FromResult(value);
    }

    public ValueTask<ProductDto> ProductAsync()
    {
        Interlocked.Increment(ref _product);
        return ValueTask.FromResult(new ProductDto { Stock = null, Labels = { ["tea"] = "茶" } });
    }

    internal async Task VerifyAsync()
    {
        await _stopped.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var expected = 5 * Input.Cases.Count();
        Console.WriteLine($"Server calls Tiny={_tiny}, Order={_order}, Bulk={_bulk}, Product={_product}, " +
            $"Probes={_probes}, Cancelled={_cancelled}.");
        if (_tiny != expected + 1 || _order != expected || _bulk != expected + 1 || _product != 1 ||
            _combined != 3 || _probes != 3 || _cancelled != 2)
            throw new InvalidDataException("Missing or duplicate calls.");
    }
}
