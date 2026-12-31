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
store.Verify();

internal sealed class Store : IStore
{
    private int _tiny, _order, _bulk, _product, _combined;

    public async IAsyncEnumerable<int> CombineAsync(IAsyncEnumerable<int> left, IAsyncEnumerable<int> right,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _combined);
        await foreach (var value in left.WithCancellation(cancellationToken)) yield return value;
        await foreach (var value in right.WithCancellation(cancellationToken)) yield return value;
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

    internal void Verify()
    {
        var expected = 5 * Input.Cases.Count();
        Console.WriteLine($"Server calls Tiny={_tiny}, Order={_order}, Bulk={_bulk}, Product={_product}.");
        if (_tiny != expected + 1 || _order != expected || _bulk != expected + 1 || _product != 1 || _combined != 3)
            throw new InvalidDataException("Missing or duplicate calls.");
    }
}
