using System.Net.WebSockets;
using System.Text.Json;
using SharpLink.Interop.JsonRpc;
using SharpLink.Schema;

namespace SharpLink.IntegrationTests;

[RpcContract, SharpLinkDiscoverable]
public interface IJsonResponses : IService
{
    [NonCancellable] ValueTask<string> RequiredAsync();
    [NonCancellable] ValueTask<string?> OptionalAsync();
    [NonCancellable] ValueTask AckAsync();
    IAsyncEnumerable<string> RequiredItemsAsync(CancellationToken cancellationToken);
    IAsyncEnumerable<string?> OptionalItemsAsync(CancellationToken cancellationToken);
}

public sealed partial class JsonRpcGatewayTests
{
    [Test]
    public async Task TypedCallbackEnforcesResponseNullabilityAndAllowsEmptyAcknowledgements()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        await using var gateway = PeerGateway();
        gateway.RegisterPeerContract<IJsonResponses>(identity => identity.HasScope("read"));
        await using var app = await StartPeerHostAsync(gateway, ct);
        using var socket = CreateSocket();
        await socket.ConnectAsync(PeerAddress(app), ct);
        var proxy = (await ConnectedAsync(gateway, ct)).GetProxy<IJsonResponses>();

        var required = proxy.RequiredAsync().AsTask();
        await ReplyAsync(socket, CallbackId(await ReceiveAsync(socket, ct)), "null", ct);
        await PeerFailureAsync(required, SharpLinkErrorCode.DataLoss, ct);

        var optional = proxy.OptionalAsync().AsTask();
        await ReplyAsync(socket, CallbackId(await ReceiveAsync(socket, ct)), "null", ct);
        Check(await optional.WaitAsync(ct) is null);
        var ack = proxy.AckAsync().AsTask();
        await ReplyAsync(socket, CallbackId(await ReceiveAsync(socket, ct)), "null", ct);
        await ack.WaitAsync(ct);
        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, ct);
    }

    [Test]
    public async Task TypedCallbackCancelsInvalidStreamAndReleasesCapacityForNullableItems()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        await using var gateway = PeerGateway();
        gateway.RegisterPeerContract<IJsonResponses>(identity => identity.HasScope("read"));
        await using var app = await StartPeerHostAsync(gateway, ct);
        using var socket = CreateSocket();
        await socket.ConnectAsync(PeerAddress(app), ct);
        var proxy = (await ConnectedAsync(gateway, ct)).GetProxy<IJsonResponses>();

        await SendAsync(socket, FlowCapabilities.Replace("streams/1", "other/1", StringComparison.Ordinal), ct);
        Check((await ReceiveAsync(socket, ct)).GetProperty("result").GetProperty("extensions").GetArrayLength() == 0);
        await using (var unavailable = proxy.RequiredItemsAsync(ct).GetAsyncEnumerator(ct))
            await PeerFailureAsync(unavailable.MoveNextAsync().AsTask(), SharpLinkErrorCode.Unimplemented, ct);
        await NegotiateOutputAsync(socket, ct);
        ReverseOutput rejected;
        await using (var invalid = proxy.RequiredItemsAsync(ct).GetAsyncEnumerator(ct))
        {
            var next = invalid.MoveNextAsync().AsTask();
            rejected = await SendNullAsync();
            await PeerFailureAsync(next, SharpLinkErrorCode.DataLoss, ct);
        }
        rejected.CheckCancel(await ReceiveAsync(socket, ct));

        // Reuse the callback and stream budgets with a fresh ordinal. Only a delivered item earns credit.
        await using (var valid = proxy.OptionalItemsAsync(ct).GetAsyncEnumerator(ct))
        {
            var first = valid.MoveNextAsync().AsTask();
            var output = await SendNullAsync();
            Check(output.Id != rejected.Id && output.Call != rejected.Call);
            Check(await first.WaitAsync(ct) && valid.Current is null);
            var done = valid.MoveNextAsync().AsTask();
            output.CheckCredit(await ReceiveAsync(socket, ct));
            await SendAsync(socket, rejected.Finish(0), ct);
            await SendAsync(socket, output.Finish(1), ct);
            Check(!await done.WaitAsync(ct));
        }
        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, ct);

        async Task<ReverseOutput> SendNullAsync()
        {
            var output = ReadReverseOutput(await ReceiveAsync(socket, ct));
            await SendAsync(socket, "[" + output.Accepted + "," + output.Item(0, "null") + "]", ct);
            return output;
        }
    }

    [Test]
    public async Task RegisteredStreamCompletesWithOnlyCommittedItemsOnUnexpectedNull()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        await using var gateway = PeerGateway(2);
        gateway.RegisterService<IJsonResponses>(new NullResponses());
        await using var app = await StartPeerHostAsync(gateway, ct);
        using var socket = CreateSocket();
        await socket.ConnectAsync(PeerAddress(app), ct);

        const string open = """
            {"jsonrpc":"2.0","id":1,"method":"IJsonResponses.RequiredItemsAsync",
             "_meta":{"streams":{"version":1,"call":"d:1","inputs":[],"outputCredit":1}}}
            """;
        await SendAsync(socket, open, ct);
        var unavailable = await ReceiveAsync(socket, ct);
        Check(unavailable.GetProperty("id").GetInt32() == 1 && Error(unavailable) == -32601);
        await NegotiateOutputAsync(socket, ct);
        await SendAsync(socket, open, ct);
        CheckAcceptedOutput(await ReceiveAsync(socket, ct), "d:1");
        var first = OutputParams(await ReceiveAsync(socket, ct), "item", "d:1");
        Check(first.GetProperty("seq").GetInt32() == 0 && first.GetProperty("data").ValueEquals("null"));
        // The first item spent the sole credit. The rejected second item must immediately
        // fail the original request, without another item or a successful half-close.
        var failure = await ReceiveAsync(socket, ct);
        Check(failure.GetProperty("id").GetInt32() == 1 && Error(failure) == -32603);
        Check(failure.GetProperty("error").GetProperty("data").GetProperty("code").ValueEquals("Internal"));

        await SendAsync(socket, """
            {"jsonrpc":"2.0","id":2,"method":"IJsonResponses.OptionalItemsAsync",
             "_meta":{"streams":{"version":1,"call":"d:2","inputs":[],"outputCredit":1}}}
            """, ct);
        CheckAcceptedOutput(await ReceiveAsync(socket, ct), "d:2");
        var item = OutputParams(await ReceiveAsync(socket, ct), "item", "d:2");
        Check(item.GetProperty("seq").GetInt32() == 0 && item.GetProperty("data").ValueKind == JsonValueKind.Null);
        var complete = OutputParams(await ReceiveAsync(socket, ct), "complete", "d:2");
        Check(complete.GetProperty("count").GetInt32() == 1 && !complete.TryGetProperty("error", out _));
        CheckOutputResult(await ReceiveAsync(socket, ct), 2, "d:2", 1);
        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, ct);
    }

    [Test]
    public async Task BinaryHandlersHonorEachMethodsResponseNullabilityForTheSameWireType()
    {
        await using var gateway = new JsonRpcBridgeDispatcher();
        var schema = new SharpLinkContractSchema("Values", "1", 11, [new("string", SchemaTypeKind.String)],
            [new("Required", 21, 31, -1, 0), new("Optional", 22, 32, -1, 0, ResponseNullable: true)]);
        gateway.RegisterContract(schema,
            new Dictionary<string, Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask<ReadOnlyMemory<byte>>>>
            {
                ["Required"] = Null,
                ["Optional"] = Null
            });

        var required = await CallAsync(gateway, """{"jsonrpc":"2.0","id":1,"method":"Values.Required"}""");
        Check(required.GetProperty("error").GetProperty("data").GetProperty("code").ValueEquals("DataLoss"));
        var optional = await CallAsync(gateway, """{"jsonrpc":"2.0","id":2,"method":"Values.Optional"}""");
        Check(optional.GetProperty("result").ValueKind == JsonValueKind.Null);

        static ValueTask<ReadOnlyMemory<byte>> Null(ReadOnlyMemory<byte> _, CancellationToken token)
            => ValueTask.FromResult<ReadOnlyMemory<byte>>(new byte[] { 255, 255, 255, 255 });
    }

    [Test]
    public async Task BinaryHandlerParametersRequireAnObjectOrArrayEvenForScalarRoots()
    {
        await using var gateway = new JsonRpcBridgeDispatcher();
        var schema = new SharpLinkContractSchema("Values", "1", 11,
        [
            new("int", SchemaTypeKind.Int32),
            new("string", SchemaTypeKind.String),
            new("int[]", SchemaTypeKind.Array, ElementTypeIndex: 0),
            new("map", SchemaTypeKind.Map, ElementTypeIndex: 0, KeyTypeIndex: 1),
            new("box", SchemaTypeKind.Struct, Fields: [new(0, "value", 0)]),
            new("args", SchemaTypeKind.Arguments, Fields: [new(0, "value", 0)]),
            new("int?", SchemaTypeKind.Nullable, ElementTypeIndex: 0),
            new("wrapped", SchemaTypeKind.GeneratedNullable, ElementTypeIndex: 2)
        ],
        [
            new("Echo", 21, 31, 0, 0), new("Text", 22, 32, 1, 1),
            new("Items", 23, 33, 2, 2), new("Map", 24, 34, 3, 3),
            new("Box", 25, 35, 4, 4), new("Args", 26, 36, 5, 0),
            new("Maybe", 27, 37, 6, 6, ResponseNullable: true), new("Wrapped", 28, 38, 7, 7)
        ]);
        var calls = 0;
        var handlers = new Dictionary<string, Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask<ReadOnlyMemory<byte>>>>();
        foreach (var method in schema.Methods)
            handlers.Add(method.Name, (bytes, _) =>
            {
                calls++;
                return ValueTask.FromResult(bytes);
            });
        gateway.RegisterContract(schema, handlers);

        Check((await InvokeAsync("Echo", "[42]")).GetProperty("result").GetInt32() == 42);
        Check(Error(await InvokeAsync("Echo", "42")) == -32602);
        Check(Error(await InvokeAsync("Text", "\"hello\"")) == -32602);
        Check(Error(await InvokeAsync("Maybe", "null")) == -32602);
        foreach (var invalid in new[] { "[]", "[1,2]", "[\"42\"]", "[null]", "[[42]]", "{}" })
            Check(Error(await InvokeAsync("Echo", invalid)) == -32602);
        Check(calls == 1);
        Check((await InvokeAsync("Text", "[\"hello\"]")).GetProperty("result").ValueEquals("hello"));
        Check((await InvokeAsync("Maybe", "[null]")).GetProperty("result").ValueKind == JsonValueKind.Null);

        // A singleton array remains the whole input for collections, DTOs and parameter vectors.
        Check((await InvokeAsync("Items", "[42]")).GetProperty("result")[0].GetInt32() == 42);
        Check((await InvokeAsync("Wrapped", "[42]")).GetProperty("result")[0].GetInt32() == 42);
        Check((await InvokeAsync("Map", "{\"key\":42}")).GetProperty("result").GetProperty("key").GetInt32() == 42);
        Check((await InvokeAsync("Box", "[42]")).GetProperty("result").GetProperty("value").GetInt32() == 42);
        Check((await InvokeAsync("Args", "[42]")).GetProperty("result").GetInt32() == 42);
        Check((await InvokeAsync("Args", "{\"value\":42}")).GetProperty("result").GetInt32() == 42);

        Task<JsonElement> InvokeAsync(string method, string parameters) => CallAsync(gateway,
            $$"""{"jsonrpc":"2.0","id":1,"method":"Values.{{method}}","params":{{parameters}} }""");
    }

    private sealed class NullResponses : IJsonResponses
    {
        public ValueTask<string> RequiredAsync() => ValueTask.FromResult("valid");
        public ValueTask<string?> OptionalAsync() => ValueTask.FromResult<string?>(null);
        public ValueTask AckAsync() => default;

        public async IAsyncEnumerable<string> RequiredItemsAsync([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.Yield();
            yield return "null";
            yield return null!;
        }

        public async IAsyncEnumerable<string?> OptionalItemsAsync([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.Yield();
            yield return null;
        }
    }
}
