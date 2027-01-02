using System.Text.Json.Nodes;
using SharpLink.DynamicClient;
using SharpLink.DynamicClient.Emit;

namespace SharpLink.IntegrationTests;

[RpcContract, SharpLinkDiscoverable]
public interface IEmitV5 : IService
{
    ValueTask<int> SumAsync(IAsyncEnumerable<int> left, int offset, IAsyncEnumerable<int> right, CancellationToken token);
    IAsyncEnumerable<int> JoinAsync(IAsyncEnumerable<int> left, int offset, IAsyncEnumerable<int> right, CancellationToken token);
    IAsyncEnumerable<int> RangeAsync(int count, CancellationToken token);
    IAsyncEnumerable<int> EmptyAsync(CancellationToken token);
    IAsyncEnumerable<EmitV5Product> ProductsAsync(bool fail, CancellationToken token);
    [Oneway] ValueTask PostAsync(IAsyncEnumerable<int> values, CancellationToken token);
    [NonCancellable] ValueTask<EmitV5Product> ProductAsync();
}

public sealed class EmitV5Product
{
    [RpcMember(1)] public int? Stock { get; set; }
    [RpcMember(2)] public Dictionary<string, string> Labels { get; set; } = [];
}

internal sealed class EmitV5Service : IEmitV5
{
    internal readonly TaskCompletionSource<int> Posted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal int Joined;
    internal int EmptyCalls;

    public async ValueTask<int> SumAsync(IAsyncEnumerable<int> left, int offset,
        IAsyncEnumerable<int> right, CancellationToken token)
    {
        await foreach (var value in left.WithCancellation(token)) offset += value;
        await foreach (var value in right.WithCancellation(token)) offset += value * 3;
        return offset;
    }

    public async IAsyncEnumerable<int> JoinAsync(IAsyncEnumerable<int> left, int offset,
        IAsyncEnumerable<int> right, [EnumeratorCancellation] CancellationToken token)
    {
        Interlocked.Increment(ref Joined);
        await foreach (var value in left.WithCancellation(token)) yield return value + offset;
        await foreach (var value in right.WithCancellation(token)) yield return value - offset;
    }

    public async IAsyncEnumerable<int> RangeAsync(int count, [EnumeratorCancellation] CancellationToken token)
    {
        await Task.Yield();
        for (var i = 0; i < count; i++)
        {
            token.ThrowIfCancellationRequested();
            yield return i;
        }
    }

    public async IAsyncEnumerable<int> EmptyAsync([EnumeratorCancellation] CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Interlocked.Increment(ref EmptyCalls);
        await Task.Yield();
        yield break;
    }

    public async IAsyncEnumerable<EmitV5Product> ProductsAsync(bool fail, [EnumeratorCancellation] CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        yield return await ProductAsync();
        if (fail) throw new InvalidOperationException("Failure after a product.");
    }

    public async ValueTask PostAsync(IAsyncEnumerable<int> values, CancellationToken token)
    {
        var total = 0;
        await foreach (var value in values.WithCancellation(token)) total += value;
        Posted.TrySetResult(total);
    }

    public ValueTask<EmitV5Product> ProductAsync() =>
        ValueTask.FromResult(new EmitV5Product { Stock = null, Labels = { ["tea"] = "茶" } });
}

public partial class IntegrationBehaviorTests
{
    [Test]
    public async Task EmitV5ReplaysNativeStreamsAndRetainsAnActiveReader()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        var service = new EmitV5Service();
        var host = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .AddService<IEmitV5>(service)
            .RequireAuthentication()
            .UseAuthenticator(SharpLinkAuthenticator.CreateServer(static (_, _) => ValueTask.FromResult(
                SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext("reader")))))
            .EnableSchemaIntrospection(options =>
            {
                options.Allow<IEmitV5>();
                options.Authorize = static auth => auth.Subject == "reader";
            });
        var port = ((IPEndPoint)host.Transport!.LocalEndPoint!).Port;
        await using var server = host.Build();
        await server.StartAsync(ct);
        await using var client = SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", port).UseRequestTimeout()
            .UseAuthenticator(SharpLinkAuthenticator.CreateClient(
                static _ => ValueTask.FromResult<ReadOnlyMemory<byte>>("reader"u8.ToArray())))
            .RequireContract<IEmitV5>().Build();
        await client.ConnectAsync(ct);
        var view = await SharpLinkDynamicClient.CreateAsync(client, nameof(IEmitV5), ct);
        using var fallback = view.CreatePlan(DynamicExecutionPolicy.PreferEmit);
        var interpreted = fallback.BindMethod("JoinAsync");
        Ensure(interpreted.Backend == DynamicBackend.Interpreted && interpreted.Reason is not null &&
            interpreted.ValueShape == DynamicValueShape.Utf8JsonOrNode, "explicit provider required");
        Ensure(CaptureException(() => view.CreatePlan(DynamicExecutionPolicy.EmitRequired).Dispose())
            is NotSupportedException, "required provider fails during planning");

        var expected = new List<int>();
        await foreach (var item in client.GetProxy<IEmitV5>().JoinAsync(Items(1, 2), 5, Items(3), ct))
            expected.Add(item);
        var json = new List<int>();
        await foreach (var item in interpreted.InvokeNodeDuplexAsync(new JsonObject { ["offset"] = 5 },
            new Dictionary<string, IAsyncEnumerable<JsonNode?>>
            {
                ["right"] = Items<JsonNode?>(3),
                ["left"] = Items<JsonNode?>(1, 2)
            }, ct))
            json.Add(item!.GetValue<int>());
        Ensure(expected.SequenceEqual(new[] { 6, 7, -2 }) && expected.SequenceEqual(json), "static and interpreted duplex");

        using var plan = view.CreatePlan(DynamicExecutionPolicy.EmitRequired, new SharpLinkEmitProvider());
        var product = (ITuple)(await plan.BindMethod("ProductAsync").InvokeAsync(cancellationToken: ct))!;
        Ensure(product[0] is null && product[1] is Dictionary<string, string> labels && labels["tea"] == "茶",
            "stock and labels from a generated service");
        var join = plan.BindMethod("JoinAsync");
        var args = join.CreateArguments(5);
        Ensure(join.Backend == DynamicBackend.Emit && join.ValueShape == DynamicValueShape.Clr,
            "backend fixed before dispatch");
        Ensure(CaptureException(() => join.InvokeNodeAsync()) is InvalidOperationException,
            "no implicit conversion or retry");
        var sources = new Dictionary<string, IAsyncEnumerable<object?>>(StringComparer.OrdinalIgnoreCase)
        {
            ["Right"] = Items<object?>(3),
            ["left"] = Items<object?>(1, 2)
        };
        Ensure(CaptureException(() => join.InvokeDuplexAsync(args, sources, ct))
            is SharpLinkException { Code: SharpLinkErrorCode.InvalidArgument }, "ordinal stream names");
        sources.Remove("Right");
        Ensure(CaptureException(() => join.InvokeDuplexAsync(args, sources, ct))
            is SharpLinkException { Code: SharpLinkErrorCode.InvalidArgument }, "all streams required");
        sources.Add("right", Items<object?>(3));
        var rows = join.InvokeDuplexAsync(args, sources, ct);
        Ensure(service.Joined == 2, "no eager dispatch");
        var results = new List<int>();
        await foreach (var item in rows) results.Add((int)item!);
        Ensure(expected.SequenceEqual(results) && service.Joined == 3, "one emitted duplex request");
        Ensure(CaptureException(() => rows.GetAsyncEnumerator(ct)) is InvalidOperationException, "single reader");

        var sum = plan.BindMethod("SumAsync");
        var sumArgs = sum.CreateArguments(5);
        Ensure(await sum.InvokeClientStreamingAsync(sumArgs, sources, ct) is 17, "two named inputs");
        sources["left"] = Items<object?>();
        Ensure(await sum.InvokeClientStreamingAsync(sumArgs, sources, ct) is 14, "independent half-close");
        var post = plan.BindMethod("PostAsync");
        Ensure(await post.InvokeClientStreamingAsync(null, new Dictionary<string, IAsyncEnumerable<object?>>
        {
            ["values"] = Items<object?>(2, 3)
        }, ct) is null && await service.Posted.Task.WaitAsync(ct) == 5, "one-way upload");

        foreach (var afterItem in new[] { false, true })
        {
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            sources["left"] = Blocked(started, stopped);
            sources["right"] = Fail(started.Task, afterItem, ct);
            var error = await CaptureExceptionAsync(sum.InvokeClientStreamingAsync(sumArgs, sources, ct).AsTask());
            Ensure(error != null && !ct.IsCancellationRequested, "producer failure before or after data");
            await stopped.Task.WaitAsync(ct);
        }

        var range = plan.BindMethod("RangeAsync");
        await using var reader = range.InvokeServerStreamingAsync(range.CreateArguments(2), ct).GetAsyncEnumerator(ct);
        Ensure(await reader.MoveNextAsync() && reader.Current is 0, "first item");
        plan.Dispose();
        Ensure(CaptureException(() => range.CreateArguments(3)) is ObjectDisposedException, "no new DTO after disposal");
        Ensure(await reader.MoveNextAsync() && reader.Current is 1 && !await reader.MoveNextAsync(),
            "active reader retains the plan through the terminal frame");

        static async IAsyncEnumerable<T> Items<T>(params T[] items)
        {
            await Task.Yield();
            foreach (var item in items) yield return item;
        }

        static async IAsyncEnumerable<object?> Blocked(TaskCompletionSource started, TaskCompletionSource stopped,
            [EnumeratorCancellation] CancellationToken token = default)
        {
            started.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            finally { stopped.TrySetResult(); }
            yield break;
        }

        static async IAsyncEnumerable<object?> Fail(Task started, bool afterItem, [EnumeratorCancellation] CancellationToken token)
        {
            await started.WaitAsync(token);
            if (afterItem) yield return 1;
            throw new InvalidOperationException("Producer failed.");
        }
    }
}
