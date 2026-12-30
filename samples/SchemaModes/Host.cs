using System.Net;
using System.Security.Cryptography;
using SchemaModes;
using SharpLink.Abstractions;
using SharpLink.Schema;
using SharpLink.Server;

var store = new Store();
var host = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback).AddService<IStore>(store)
    .RequireAuthentication()
    .UseAuthenticator(SharpLinkAuthenticator.CreateServer(static (request, _) =>
        ValueTask.FromResult(CryptographicOperations.FixedTimeEquals(request.Payload.Span, Connection.Token)
            ? SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext("reader", scopes: ["schema.read"]))
            : SharpLinkAuthenticationResult.Reject())))
    .EnableSchemaIntrospection(options =>
    {
        options.Allow<IStore>();
        options.Authorize = static auth => auth.HasScope("schema.read");
    });
var port = ((IPEndPoint)host.Transport!.LocalEndPoint!).Port;
await using var server = host.Build();
await server.StartAsync();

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
    private int _tiny, _order, _bulk, _product;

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
        if (_tiny != expected || _order != expected || _bulk != expected || _product != 1)
            throw new InvalidDataException("Missing or duplicate calls.");
    }
}
