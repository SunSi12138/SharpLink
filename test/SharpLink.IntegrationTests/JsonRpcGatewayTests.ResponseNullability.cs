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

        await using (var invalid = proxy.RequiredItemsAsync(ct).GetAsyncEnumerator(ct))
        {
            var next = invalid.MoveNextAsync().AsTask();
            await SendNullAsync();
            await PeerFailureAsync(next, SharpLinkErrorCode.DataLoss, ct);
        }
        var cancel = await ReceiveAsync(socket, ct);
        Check(cancel.GetProperty("method").ValueEquals("$/stream/cancel"));
        Check(cancel.GetProperty("params").GetProperty("streamId").ValueEquals("r"));

        // The same ID, callback slot and stream slot can be reused. Only a delivered item earns credit.
        await using (var valid = proxy.OptionalItemsAsync(ct).GetAsyncEnumerator(ct))
        {
            var first = valid.MoveNextAsync().AsTask();
            await SendNullAsync();
            Check(await first.WaitAsync(ct) && valid.Current is null);
            var done = valid.MoveNextAsync().AsTask();
            Check((await ReceiveAsync(socket, ct)).GetProperty("method").ValueEquals("$/stream/credit"));
            await SendAsync(socket, """{"jsonrpc":"2.0","method":"$/stream/complete","params":{"streamId":"r","count":1}}""", ct);
            Check(!await done.WaitAsync(ct));
        }
        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, ct);

        async Task SendNullAsync()
        {
            var ack = StreamAck(CallbackId(await ReceiveAsync(socket, ct)));
            const string item = """{"jsonrpc":"2.0","method":"$/stream/item","params":{"streamId":"r","seq":0,"data":null}}""";
            await SendAsync(socket, "[" + ack + "," + item + "]", ct);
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

        await SendAsync(socket, """{"jsonrpc":"2.0","id":1,"method":"IJsonResponses.RequiredItemsAsync"}""", ct);
        var id = (await ReceiveAsync(socket, ct)).GetProperty("result").GetProperty("streamId").GetString();
        var first = (await ReceiveAsync(socket, ct)).GetProperty("params");
        Check(first.GetProperty("seq").GetInt32() == 0 && first.GetProperty("data").ValueEquals("null"));
        // StreamWindow is one. The rejected second item must not wait for credit or consume a sequence number.
        var failure = await CompleteAsync(id);
        Check(failure.GetProperty("error").GetProperty("data").GetProperty("code").ValueEquals("Internal"));

        await SendAsync(socket, """{"jsonrpc":"2.0","id":2,"method":"IJsonResponses.OptionalItemsAsync"}""", ct);
        var nextId = (await ReceiveAsync(socket, ct)).GetProperty("result").GetProperty("streamId").GetString();
        var item = (await ReceiveAsync(socket, ct)).GetProperty("params");
        Check(item.GetProperty("data").ValueKind == JsonValueKind.Null);
        Check(!(await CompleteAsync(nextId)).TryGetProperty("error", out _));
        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, ct);

        async Task<JsonElement> CompleteAsync(string? streamId)
        {
            var frame = await ReceiveAsync(socket, ct);
            Check(frame.GetProperty("method").ValueEquals("$/stream/complete"));
            var parameters = frame.GetProperty("params");
            Check(parameters.GetProperty("streamId").GetString() == streamId && parameters.GetProperty("count").GetInt32() == 1);
            return parameters;
        }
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
        await CheckBinaryHandlerParametersAsync();

        static ValueTask<ReadOnlyMemory<byte>> Null(ReadOnlyMemory<byte> _, CancellationToken token)
            => ValueTask.FromResult<ReadOnlyMemory<byte>>(new byte[] { 255, 255, 255, 255 });
    }

    private static async Task CheckBinaryHandlerParametersAsync()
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
        Check((await InvokeAsync("Echo", "42")).GetProperty("result").GetInt32() == 42);
        foreach (var invalid in new[] { "[]", "[1,2]", "[\"42\"]", "[null]", "[[42]]", "{}" })
            Check(Error(await InvokeAsync("Echo", invalid)) == -32602);
        Check(calls == 2);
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
