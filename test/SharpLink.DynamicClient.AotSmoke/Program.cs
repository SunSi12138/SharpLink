using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using SharpLink.Abstractions;
using SharpLink.Client;
using SharpLink.DynamicClient;
using SharpLink.Sdk;
using SharpLink.Server;

namespace SharpLink.DynamicClient.AotSmoke;

internal static class Program
{
    public static async Task Main()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        var name = "sl-dynamic-" + Guid.NewGuid().ToString("N");
        var inventory = new Inventory();
        await using var server = SharpLinkServerBuilder.Create()
            .UseNamedPipe(name)
            .RequireAuthentication()
            .UseAuthenticator(SharpLinkAuthenticator.CreateServer(static (request, _) =>
                ValueTask.FromResult(request.Payload.Span.SequenceEqual("local-probe"u8)
                    ? SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext("probe", scopes: ["schema.read"]))
                    : SharpLinkAuthenticationResult.Reject())))
            .EnableSchemaIntrospection(options =>
            {
                options.Allow<IInventory>();
                options.Authorize = static auth => auth.HasScope("schema.read");
            })
            .AddService<IInventory>(inventory)
            .Build();
        await server.StartAsync(ct);

        await using var client = SharpLinkClientBuilder.Create()
            .UseNamedPipe(name)
            .UseRequestTimeout()
            .UseAuthenticator(SharpLinkAuthenticator.CreateClient(static _ =>
                ValueTask.FromResult<ReadOnlyMemory<byte>>("local-probe"u8.ToArray())))
            .BuildSchemaOnlyClient();
        await client.ConnectAsync(ct);
        // Even though the service is hosted in this process, the client has no generated proxy.
        await RejectAsync(SharpLinkErrorCode.Unavailable, () =>
        {
            _ = client.GetProxy<IInventory>();
            return Task.CompletedTask;
        });

        var remote = await SharpLinkDynamicClient.CreateAsync(client, "IInventory", ct);
        Check(remote.Schema.Version == "1" && remote.Schema.ContractName == "IInventory");
        var document = await client.GetSchemaAsync(remote.Schema.ContractId, ct);
        var wrong = document.Entry with { AssemblyHash = new RpcHash128(document.Entry.AssemblyHash.High ^ 1UL, document.Entry.AssemblyHash.Low) };
        await RejectAsync(SharpLinkErrorCode.FailedPrecondition, () =>
            SharpLinkDynamicClient.Create(client, document with { Entry = wrong }).PrepareAsync(TimeSpan.FromSeconds(3), ct).AsTask());

        var second = SharpLinkDynamicClient.Create(client, document);
        await Task.WhenAll(remote.PrepareAsync(TimeSpan.FromSeconds(5), ct).AsTask(),
            second.PrepareAsync(TimeSpan.FromSeconds(5), ct).AsTask());

        var result = await remote.InvokeAsync("QuoteAsync",
            """{"multiplier":3,"line":{"Quantities":[2,3],"Name":"茶","Limit":null}}"""u8.ToArray(), cancellationToken: ct);
        using (var json = JsonDocument.Parse(result))
        {
            Check(json.RootElement.GetProperty("Name").GetString() == "茶");
            Check(json.RootElement.GetProperty("Limit").GetInt32() == 15);
            Check(json.RootElement.GetProperty("Quantities")[1].GetInt32() == 3);
        }

        await RejectAsync(SharpLinkErrorCode.InvalidArgument, () =>
            remote.InvokeAsync("QuoteAsync", """{"multiplier":3}"""u8.ToArray(), cancellationToken: ct).AsTask());
        await RejectAsync(SharpLinkErrorCode.Unimplemented, () => remote.InvokeAsync("Unknown", cancellationToken: ct).AsTask());
        await RejectAsync(SharpLinkErrorCode.InvalidArgument, () => remote.InvokeAsync("RangeAsync", cancellationToken: ct).AsTask());
        await RejectAsync(SharpLinkErrorCode.InvalidArgument, () =>
            remote.InvokeAsync("CountAsync", "[1]"u8.ToArray(), cancellationToken: ct).AsTask());
        Check((await second.InvokeAsync("CountAsync", cancellationToken: ct)).AsSpan().SequenceEqual("1"u8));

        Check((await remote.InvokeAsync("NotifyAsync", "[8]"u8.ToArray(), cancellationToken: ct)).AsSpan().SequenceEqual("null"u8));
        Check(await inventory.Notified.Task.WaitAsync(ct) == 8);
        var values = new List<int>();
        await foreach (var bytes in remote.InvokeServerStreamingAsync("RangeAsync", "[3]"u8.ToArray(), cancellationToken: ct))
            values.Add(Number(bytes));
        Check(values.SequenceEqual(new[] { 0, 1, 2 }));

        var inputs = new Dictionary<string, IAsyncEnumerable<ReadOnlyMemory<byte>>>
        {
            ["right"] = Items(),
            ["left"] = Items()
        };
        var sum = await remote.InvokeClientStreamingAsync("SumAsync", inputs,
            """{"offset":5}"""u8.ToArray(), cancellationToken: ct);
        Check(Number(sum) == 25);
        inputs.Remove("right");
        await RejectAsync(SharpLinkErrorCode.InvalidArgument, () =>
            remote.InvokeClientStreamingAsync("SumAsync", inputs, "[5]"u8.ToArray(), cancellationToken: ct).AsTask());

        values.Clear();
        await foreach (var bytes in remote.InvokeDuplexStreamingAsync("DoubleAsync", inputs, cancellationToken: ct))
            values.Add(Number(bytes));
        Check(values.SequenceEqual(new[] { 4, 6 }));
        await ExerciseNodesAsync(remote, ct);
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        try
        {
            await remote.InvokeAsync("CountAsync", cancellationToken: canceled.Token);
            throw new InvalidOperationException("Canceled call ran.");
        }
        catch (OperationCanceledException) when (canceled.IsCancellationRequested) { }
        Console.WriteLine("DYNAMIC_CLIENT_AOT_SMOKE_PASS");
    }

    private static async Task ExerciseNodesAsync(SharpLinkDynamicClient remote, CancellationToken ct)
    {
        var tree = JsonNode.Parse("""{"line":{"Limit":null,"Quantities":[2,3],"Name":"茶"},"multiplier":3}""")!;
        var result = await remote.InvokeNodeAsync("QuoteAsync", tree, cancellationToken: ct);
        Check(result!["Name"]!.GetValue<string>() == "茶" && result["Limit"]!.GetValue<int>() == 15);

        var args = new Dictionary<string, JsonNode?>
        {
            ["multiplier"] = 7,
            ["line"] = tree["line"]
        };
        var named = await remote.InvokeNamedAsync("QuoteAsync", args, cancellationToken: ct);
        Check(ReferenceEquals(args["line"]!.Parent, tree) && named!["Limit"]!.GetValue<int>() == 35);
        args.Remove("line");
        args.Add("Line", tree["line"]);
        await RejectAsync(SharpLinkErrorCode.InvalidArgument, () =>
            remote.InvokeNamedAsync("QuoteAsync", args, cancellationToken: ct).AsTask());
        Check((await remote.InvokeNodeAsync("CountAsync", cancellationToken: ct))!.GetValue<int>() == 3);
        Check(await remote.InvokeNodeAsync("NotifyAsync", new JsonArray(9), cancellationToken: ct) is null);

        var results = new List<int>();
        await foreach (var item in remote.InvokeNodeServerStreamingAsync("RangeAsync", new JsonArray(3), cancellationToken: ct))
            results.Add(item!.GetValue<int>());
        Check(results.SequenceEqual(new[] { 0, 1, 2 }));
        var streams = new Dictionary<string, IAsyncEnumerable<JsonNode?>> { ["right"] = Nodes(), ["left"] = Nodes() };
        var total = await remote.InvokeNodeClientStreamingAsync("SumAsync", streams,
            new JsonObject { ["offset"] = 5 }, cancellationToken: ct);
        Check(total!.GetValue<int>() == 25);
        streams.Remove("right");
        results.Clear();
        await foreach (var item in remote.InvokeNodeDuplexStreamingAsync("DoubleAsync", streams, cancellationToken: ct))
            results.Add(item!.GetValue<int>());
        Check(results.SequenceEqual(new[] { 4, 6 }));

        static async IAsyncEnumerable<JsonNode?> Nodes()
        {
            yield return 2;
            await Task.Yield();
            yield return 3;
        }
    }

    private static async IAsyncEnumerable<ReadOnlyMemory<byte>> Items()
    {
        yield return "2"u8.ToArray();
        await Task.Yield();
        yield return "3"u8.ToArray();
    }

    private static int Number(byte[] json)
    {
        using var result = JsonDocument.Parse(json);
        return result.RootElement.GetInt32();
    }

    private static async Task RejectAsync(SharpLinkErrorCode code, Func<Task> operation)
    {
        try { await operation(); }
        catch (SharpLinkException error) when (error.Code == code) { return; }
        throw new InvalidOperationException($"Expected {code}.");
    }

    private static void Check(bool condition, [CallerArgumentExpression(nameof(condition))] string? expression = null)
    {
        if (!condition) throw new InvalidOperationException(expression);
    }
}

[RpcContract, SharpLinkDiscoverable(Version = "1")]
public interface IInventory : IService
{
    [NonCancellable]
    ValueTask<Line> QuoteAsync(Line line, int multiplier);

    [NonCancellable]
    ValueTask<int> CountAsync();

    [Oneway, NonCancellable]
    ValueTask NotifyAsync(int number);

    IAsyncEnumerable<int> RangeAsync(int count, CancellationToken cancellationToken);

    ValueTask<int> SumAsync(IAsyncEnumerable<int> left, int offset, IAsyncEnumerable<int> right, CancellationToken cancellationToken);

    IAsyncEnumerable<int> DoubleAsync(IAsyncEnumerable<int> left, CancellationToken cancellationToken);
}

public sealed record Line(string Name, int[] Quantities, int? Limit);

internal sealed class Inventory : IInventory
{
    private int _quotes;
    internal TaskCompletionSource<int> Notified { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public ValueTask<Line> QuoteAsync(Line line, int multiplier)
    {
        Interlocked.Increment(ref _quotes);
        return ValueTask.FromResult(line with { Limit = line.Quantities.Sum() * multiplier });
    }

    public ValueTask<int> CountAsync() => ValueTask.FromResult(Volatile.Read(ref _quotes));

    public ValueTask NotifyAsync(int number)
    {
        Notified.TrySetResult(number);
        return ValueTask.CompletedTask;
    }

    public async IAsyncEnumerable<int> RangeAsync(int count, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        for (var n = 0; n < count; n++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Yield();
            yield return n;
        }
    }

    public async ValueTask<int> SumAsync(IAsyncEnumerable<int> left, int offset,
        IAsyncEnumerable<int> right, CancellationToken cancellationToken)
    {
        await foreach (var n in left.WithCancellation(cancellationToken)) offset += n;
        await foreach (var n in right.WithCancellation(cancellationToken)) offset += n * 3;
        return offset;
    }

    public async IAsyncEnumerable<int> DoubleAsync(IAsyncEnumerable<int> left,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var n in left.WithCancellation(cancellationToken)) yield return n * 2;
    }
}
