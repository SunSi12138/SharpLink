using System.Runtime.CompilerServices;
using System.Text.Json;
using SharpLink;
using SharpLink.Abstractions;
using SharpLink.Abstractions.Generated;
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
var contract = SharpLinkGeneratedAssemblyCatalog.CreateSnapshot().SelectMany(m => m.Contracts)
    .Single(c => c.ContractType == typeof(IStore));
var registrationMethod = contract.Methods.Single(m => m.Name == nameof(IStore.Merge));
using var schema = JsonDocument.Parse(SharpLinkGeneratedSchemas.Get<IStore>().ToArray());
var declared = schema.RootElement.GetProperty("methods").EnumerateArray()
    .Single(m => m.GetProperty("name").GetString() == nameof(IStore.Merge));
const string requestShape = "left:global::System.Collections.Generic.IAsyncEnumerable<global::Row>:stream:required;" +
    "weights:int[]:value:nullable;right:global::System.Collections.Generic.IAsyncEnumerable<int>:stream:required";
if (registrationMethod.RequestSchema != requestShape || !registrationMethod.SupportsCancellation ||
    registrationMethod.Invocation.ClientStreamCount != 2 || registrationMethod.SignatureHash == 0 ||
    schema.RootElement.GetProperty("contractId").GetInt64() != contract.ContractId ||
    declared.GetProperty("methodId").GetInt64() != registrationMethod.MethodId ||
    declared.GetProperty("signatureHash").GetUInt64() != registrationMethod.SignatureHash)
    throw new InvalidDataException("Generated manifest does not describe the three business slots.");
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
    int unweighted = await proxy.Merge(Rows(), null, Items(3, 4), ct);
    int weighted = await proxy.Merge(Rows(), [5, 7], Items(3, 4), ct);
    var joined = new List<int>();
    await foreach (var item in proxy.JoinAsync(Items(1, 2), 5, Items(3, 4), ct))
        joined.Add(item);
    if (sum != 29 || !joined.SequenceEqual([6, 7, -2, -1]) || unweighted != 73 || weighted != 64)
        throw new InvalidDataException("Reference streams failed.");
    Console.WriteLine($"{product.Labels["tea"]} {sum} {string.Join(',', joined)}");
    Console.WriteLine(FormattableString.Invariant(
        $"{contract.ContractId} {registrationMethod.MethodId} {registrationMethod.SignatureHash} {unweighted} {weighted}"));
}
if (await Console.In.ReadLineAsync(ct) != "done")
    throw new InvalidOperationException("Dynamic clients did not finish.");
Console.WriteLine(FormattableString.Invariant($"{service.Unary} {service.Sum} {service.Join} {service.Merges}"));
var runtime = $"net{Environment.Version.Major}.{Environment.Version.Minor}";
var mode = RuntimeFeature.IsDynamicCodeSupported ? "jit" : "nativeaot";
Console.WriteLine($"{runtime} {System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier} {mode}");

static IAsyncEnumerable<Row> Rows() => Items(new Row { Value = 1 }, new Row { Value = 2 });

static async IAsyncEnumerable<T> Items<T>(T first, T last)
{
    yield return first;
    await Task.Yield();
    yield return last;
}

[RpcContract, SharpLinkDiscoverable]
public interface IStore : IService
{
    [NonCancellable] ValueTask<Product> ProductAsync();
    ValueTask<int> Merge(IAsyncEnumerable<Row> left, int[]? weights, IAsyncEnumerable<int> right,
        CancellationToken token, SharpLinkCallContextValue context = default);
    ValueTask<int> SumAsync(IAsyncEnumerable<int> left, int offset, IAsyncEnumerable<int> right, CancellationToken token);
    IAsyncEnumerable<int> JoinAsync(IAsyncEnumerable<int> left, int offset, IAsyncEnumerable<int> right, CancellationToken token);
}

public sealed class Row
{
    [RpcMember(1)] public int Value { get; set; }
}

public sealed class Product
{
    [RpcMember(1)] public int? Stock { get; set; }
    [RpcMember(2)] public Dictionary<string, string> Labels { get; set; } = [];
}

[RpcService]
public sealed class Store : IStore
{
    public int Unary, Sum, Join, Merges;

    public async ValueTask<int> Merge(IAsyncEnumerable<Row> left, int[]? weights, IAsyncEnumerable<int> right,
        CancellationToken token, SharpLinkCallContextValue context = default)
    {
        Interlocked.Increment(ref Merges);
        if (context.SessionId is null || !token.CanBeCanceled)
            throw new InvalidDataException("The stub did not inject the call context and token.");
        int total = 0;
        await foreach (var row in left.WithCancellation(token)) total += row.Value * (weights?[0] ?? 1);
        await foreach (var value in right.WithCancellation(token)) total += value * (weights?[1] ?? 10);
        return total;
    }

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
