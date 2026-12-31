using System.Runtime.CompilerServices;
using SharpLink;
using SharpLink.Abstractions;
using SharpLink.Sdk;

// Only this process has the contract. Give the reference proxy a separate Node
// and an actual authenticated pipe session, like each of the dynamic clients.
using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
var ct = timeout.Token;
var verifier = SharpLinkAuthenticator.CreateServer(static (request, _) =>
    ValueTask.FromResult(request.Payload.Span.SequenceEqual("reader"u8)
        ? SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext("reader", "north", ["read"]))
        : request.Payload.Span.SequenceEqual("guest"u8)
            ? SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext("guest", "south"))
            : SharpLinkAuthenticationResult.Reject()));
var remote = SharpLinkAuthenticator.CreateServer(static (_, _) => ValueTask.FromResult(
    SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext("store"))));
var credentials = SharpLinkAuthenticator.CreateClient(static _ =>
    ValueTask.FromResult<ReadOnlyMemory<byte>>("reader"u8.ToArray()));
await using var host = SharpLinkNode.CreateBuilder().ListenPipe("in", args.Single())
    .AllowDiscovery("in").Authenticate("in", verifier).Build();
var service = new Store();
await using var registration = await host.CreateServiceAsync<IStore>(service, Expose.On("in").RequireScope("read"), ct);
await host.StartAsync(ct);
await using (var client = SharpLinkNode.CreateBuilder().DialPipe("out", args.Single())
    .Authenticate("out", remote, credentials).Build())
{
    await client.StartAsync(ct);
    await using var session = await client.OpenSessionAsync("out", ct);
    var proxy = session.GetProxy<IStore>();
    var product = await proxy.ProductAsync();
    if (product.Stock != null || product.Labels.Count != 1 || product.Labels["tea"] != "茶")
        throw new InvalidDataException("Reference unary failed.");
    int sum = await proxy.SumAsync(Items(1, 2), 5, Items(3, 4), ct);
    var joined = new List<int>();
    await foreach (var item in proxy.JoinAsync(Items(1, 2), 5, Items(3, 4), ct))
        joined.Add(item);
    if (sum != 29 || !joined.SequenceEqual([6, 7, -2, -1]))
        throw new InvalidDataException("Reference streams failed.");
    Console.WriteLine($"{product.Labels["tea"]} {sum} {string.Join(',', joined)}");
}
if (await Console.In.ReadLineAsync(ct) != "done" || service.Unary != 19 || service.Sum != 3 || service.Join != 3)
    throw new InvalidOperationException($"Unexpected invocation counts ({service.Unary}, {service.Sum}, {service.Join}).");

static async IAsyncEnumerable<int> Items(int first, int last)
{
    yield return first;
    await Task.Yield();
    yield return last;
}

[RpcContract, SharpLinkDiscoverable]
public interface IStore : IService
{
    [NonCancellable] ValueTask<Product> ProductAsync();
    ValueTask<int> SumAsync(IAsyncEnumerable<int> left, int offset, IAsyncEnumerable<int> right, CancellationToken token);
    IAsyncEnumerable<int> JoinAsync(IAsyncEnumerable<int> left, int offset, IAsyncEnumerable<int> right, CancellationToken token);
}

public sealed class Product
{
    [RpcMember(1)] public int? Stock { get; set; }
    [RpcMember(2)] public Dictionary<string, string> Labels { get; set; } = [];
}

[RpcService]
public sealed class Store : IStore
{
    public int Unary, Sum, Join;

    public ValueTask<Product> ProductAsync()
    {
        Interlocked.Increment(ref Unary);
        return ValueTask.FromResult(new Product { Stock = null, Labels = { ["tea"] = "茶" } });
    }

    public async ValueTask<int> SumAsync(IAsyncEnumerable<int> left, int offset,
        IAsyncEnumerable<int> right, CancellationToken token)
    {
        Interlocked.Increment(ref Sum);
        await foreach (int item in left.WithCancellation(token)) offset += item;
        await foreach (int item in right.WithCancellation(token)) offset += item * 3;
        return offset;
    }

    public async IAsyncEnumerable<int> JoinAsync(IAsyncEnumerable<int> left, int offset,
        IAsyncEnumerable<int> right, [EnumeratorCancellation] CancellationToken token)
    {
        Interlocked.Increment(ref Join);
        await foreach (int item in left.WithCancellation(token)) yield return item + offset;
        await foreach (int item in right.WithCancellation(token)) yield return item - offset;
    }
}
