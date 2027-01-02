using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using SharpLink.Interop.JsonRpc;

namespace SharpLink.IntegrationTests;

[RpcContract, SharpLinkDiscoverable]
public interface IJsonFlow : IService
{
    IAsyncEnumerable<int> Double(IAsyncEnumerable<int> x, CancellationToken cancellationToken);
    ValueTask<int> Total(IAsyncEnumerable<int> x, IAsyncEnumerable<int> y, CancellationToken cancellationToken);
    ValueTask<int> First(IAsyncEnumerable<int> x, CancellationToken cancellationToken);
    [Oneway, NonCancellable]
    ValueTask Record(IAsyncEnumerable<int> x);
}

[RpcService]
public sealed class JsonFlow : IJsonFlow
{
    public int Factor { get; init; } = 2;
    public int Recorded { get; private set; }

    public async IAsyncEnumerable<int> Double(IAsyncEnumerable<int> x,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var item in x.WithCancellation(cancellationToken)) yield return item * Factor;
    }

    public async ValueTask<int> Total(IAsyncEnumerable<int> x, IAsyncEnumerable<int> y, CancellationToken cancellationToken)
    {
        var result = 0;
        await foreach (var item in x.WithCancellation(cancellationToken)) result += item;
        await foreach (var item in y.WithCancellation(cancellationToken)) result += item;
        return result;
    }

    public async ValueTask<int> First(IAsyncEnumerable<int> x, CancellationToken cancellationToken)
    {
        await foreach (var item in x.WithCancellation(cancellationToken)) return item;
        return 0;
    }

    public async ValueTask Record(IAsyncEnumerable<int> x)
    {
        await foreach (var item in x) Recorded += item;
    }
}

public sealed partial class JsonRpcGatewayTests
{
    private const string FlowCapabilities = """
        {"jsonrpc":"2.0","id":16,"method":"sharplink.capabilities","params":{"extensions":["streams/1"],"window":1,"maxActiveStreams":4,"maxItemBytes":4096}}
        """;
    private const string FlowOpen = """
        {"jsonrpc":"2.0","id":17,"method":"IJsonFlow.Double","params":{},"_meta":{"streams":{"version":1,"call":"d:7","inputs":["x"],"outputCredit":1}}}
        """;
    private const string FlowItem = """
        {"jsonrpc":"2.0","method":"$/stream/item","params":{"call":"d:7","slot":"x","seq":0,"data":3}}
        """;
    private const string FlowEnd = """
        {"jsonrpc":"2.0","method":"$/stream/complete","params":{"call":"d:7","slot":"x","count":1}}
        """;

    [Test]
    public async Task V5MountedCatalogTracksAuthorizedSessionAndNeverRedirectsOnDisconnect()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        await using var server = SharpLinkNode.CreateBuilder().ListenTcp("api", IPAddress.Loopback, 0)
            .AllowAnonymous("api").AllowDiscovery("api").Build();
        await using var hidden = await server.CreateServiceAsync<IJsonFlow>(new JsonFlow(), Expose.On("api").RequireScope("private"), ct);
        await server.StartAsync(ct);
        var port = ((IPEndPoint)server.GetLocalEndPoint("api")!).Port;
        await using var client = SharpLinkNode.CreateBuilder().DialTcp("upstream", "127.0.0.1", port)
            .AllowAnonymous("upstream").UseGeneratedManifests([]).Build();
        await client.StartAsync(ct);
        await using var session = await client.OpenSessionAsync("upstream", ct);
        await using var gateway = new JsonRpcBridgeDispatcher();
        await gateway.MountSchemasAsync(session, ["SharpLink.IntegrationTests.*"], ct);
        var request = Add.Replace("IJsonGateway", typeof(IJsonGateway).FullName!, StringComparison.Ordinal);
        Check(Error(await CallAsync(gateway, request)) == -32601);
        Check((await session.ListSchemasAsync(ct)).Count == 0);

        var instance = new JsonGateway();
        await using var service = await server.CreateServiceAsync<IJsonGateway>(instance, Expose.On("api"), ct);
        await WaitForRouteAsync(true);
        Check(instance.AddCalls == 1);
        await service.RemoveServiceAsync(cancellationToken: ct);
        await WaitForRouteAsync(false);
        await using var replacement = await server.CreateServiceAsync<IJsonGateway>(new JsonGateway(), Expose.On("api"), ct);
        await WaitForRouteAsync(true);
        await session.DisposeAsync();
        await using var other = await client.OpenSessionAsync("upstream", ct);
        Check((await other.ListSchemasAsync(ct)).Count == 1);
        Check(Error(await CallAsync(gateway, request)) == -32601);

        async Task WaitForRouteAsync(bool published)
        {
            while (true)
            {
                var reply = await CallAsync(gateway, request);
                if (published && reply.TryGetProperty("result", out var result))
                {
                    Check(result.GetInt32() == 42);
                    return;
                }
                if (!published && reply.TryGetProperty("error", out _) && Error(reply) == -32601) return;
                await Task.Delay(10, ct);
            }
        }
    }

    [Test]
    public async Task V5DuplexHoldsItsNodeGenerationUntilTheInputHalfCloses()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        await using var node = SharpLinkNode.CreateBuilder().Gateway("json").AllowAnonymous("json").Build();
        await using var service = await node.CreateServiceAsync<IJsonFlow>(new JsonFlow(), Expose.On("json"), ct);
        await node.StartAsync(ct);
        await using var gateway = new JsonRpcBridgeDispatcher(new JsonRpcBridgeOptions { MaxConcurrentRequests = 1 });
        gateway.RegisterService(service, "json");
        gateway.RegisterService<IJsonGateway>(new JsonGateway());
        await using var app = await StartPeerHostAsync(gateway, ct);
        using var socket = CreateSocket();
        await socket.ConnectAsync(PeerAddress(app), ct);
        await SendAsync(socket, FlowOpen, ct);
        Check(Error(await ReceiveAsync(socket, ct)) == -32601);
        await SendAsync(socket, FlowCapabilities, ct);
        Check((await ReceiveAsync(socket, ct)).GetProperty("result").GetProperty("window").GetInt32() == 1);
        await SendAsync(socket, "[" + FlowOpen + "]", ct);
        Check(Error((await ReceiveAsync(socket, ct))[0]) == -32601);
        await SendAsync(socket, FlowOpen, ct);
        Check((await ReceiveAsync(socket, ct)).GetProperty("params").GetProperty("inputCredit").GetProperty("x").GetInt32() == 1);
        var receipt = await service.ReplaceServiceAsync(new JsonFlow { Factor = 3 }, cancellationToken: ct);
        Check(!receipt.Retirement.WhenReleased.IsCompleted);
        await SendAsync(socket, FlowItem, ct);
        var first = await ReceiveAsync(socket, ct);
        Check(first.GetProperty("method").ValueEquals("$/stream/item"));
        Check(first.GetProperty("params").GetProperty("data").GetInt32() == 6);
        Check((await ReceiveAsync(socket, ct)).GetProperty("method").ValueEquals("$/stream/credit"));
        await SendAsync(socket, Add, ct);
        Check((await ReceiveAsync(socket, ct)).GetProperty("result").GetInt32() == 42);
        await SendAsync(socket, FlowEnd, ct);
        Check((await ReceiveAsync(socket, ct)).GetProperty("method").ValueEquals("$/stream/complete"));
        var terminal = await ReceiveAsync(socket, ct);
        Check(terminal.GetProperty("id").GetInt32() == 17 && terminal.GetProperty("result").GetProperty("count").GetInt32() == 1);
        await receipt.Retirement.WhenReleased.WaitAsync(ct);
        await SendAsync(socket, FlowOpen, ct);
        Check(Error(await ReceiveAsync(socket, ct)) == -32602);
        await SendAsync(socket, FlowOpen.Replace("d:7", "d:8", StringComparison.Ordinal), ct);
        Check((await ReceiveAsync(socket, ct)).GetProperty("method").ValueEquals("$/stream/accepted"));
        await SendAsync(socket, FlowItem, ct); // The retired ordinal cannot deliver data to the new request.
        await SendAsync(socket, FlowItem.Replace("d:7", "d:8", StringComparison.Ordinal), ct);
        Check((await ReceiveAsync(socket, ct)).GetProperty("params").GetProperty("data").GetInt32() == 9);
        Check((await ReceiveAsync(socket, ct)).GetProperty("method").ValueEquals("$/stream/credit"));
        await SendAsync(socket, """{"jsonrpc":"2.0","method":"$/cancelRequest","params":{"id":17}}""", ct);
        Check(Error(await ReceiveAsync(socket, ct)) == -32001);
        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "", ct);
    }

    [Test]
    [Arguments("item", "x", 1)]
    [Arguments("item", "unknown", 0)]
    [Arguments("complete", "x", 1)]
    [Arguments("credit", "$out", 1)]
    [Arguments("cancel", "x", 0)]
    public async Task V5BadControlsAbortOnlyTheirMatchingCall(string action, string slot, int number)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        await using var gateway = new JsonRpcBridgeDispatcher();
        gateway.RegisterService<IJsonFlow>(new JsonFlow());
        var sent = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var session = new JsonRpcBridgeDispatcher.Session(gateway, "upload", null, send: (frame, _) =>
        {
            sent.SetResult(Parse(frame));
            return default;
        });
        await session.DispatchAsync(Encoding.UTF8.GetBytes(FlowCapabilities), ct);
        var result = session.DispatchAsync(Encoding.UTF8.GetBytes(FlowOpen), ct).AsTask();
        Check((await sent.Task.WaitAsync(ct)).GetProperty("method").ValueEquals("$/stream/accepted"));
        var control = $$$"""
            {"jsonrpc":"2.0","method":"$/stream/{{{action}}}","params":{"call":"d:7","slot":"{{{slot}}}","count":{{{number}}},"credit":{{{number}}},"seq":{{{number}}},"data":4}}
            """;
        Check(await session.DispatchAsync(Encoding.UTF8.GetBytes(control), ct) is null);
        var error = Parse((await result.WaitAsync(ct))!);
        Check(Error(error) == (action == "cancel" ? -32001 : -32602) && error.GetProperty("id").GetInt32() == 17);
        Check(await session.DispatchAsync(Encoding.UTF8.GetBytes(FlowEnd), ct) is null);
    }

    [Test]
    public async Task V5NamedUploadsHalfCloseIndependentlyAndEarlyReturnStopsTheProducer()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var service = new JsonFlow();
        await using var gateway = new JsonRpcBridgeDispatcher();
        gateway.RegisterService<IJsonFlow>(service);
        await using var app = await StartPeerHostAsync(gateway, ct);
        using var socket = CreateSocket();
        await socket.ConnectAsync(PeerAddress(app), ct);
        await SendAsync(socket, FlowCapabilities, ct);
        Check((await ReceiveAsync(socket, ct)).GetProperty("result").GetProperty("extensions")[0].ValueEquals("streams/1"));
        await SendAsync(socket, """
            {"jsonrpc":"2.0","id":"a","method":"IJsonFlow.Total","_meta":{"streams":{"version":1,"call":"d:7","inputs":["y","x"]}}}
            """, ct);
        var credits = (await ReceiveAsync(socket, ct)).GetProperty("params").GetProperty("inputCredit");
        Check(credits.GetProperty("x").GetInt32() == 1 && credits.GetProperty("y").GetInt32() == 1);
        await SendAsync(socket, FlowItem.Replace("\"x\"", "\"y\"", StringComparison.Ordinal), ct);
        await SendAsync(socket, FlowEnd.Replace("\"x\"", "\"y\"", StringComparison.Ordinal), ct);
        await SendAsync(socket, FlowItem, ct);
        Check((await ReceiveAsync(socket, ct)).GetProperty("method").ValueEquals("$/stream/credit"));
        await SendAsync(socket, FlowEnd, ct);
        Check((await ReceiveAsync(socket, ct)).GetProperty("result").GetInt32() == 6);
        await SendAsync(socket, """
            {"jsonrpc":"2.0","id":18,"method":"IJsonFlow.First","_meta":{"streams":{"version":1,"call":"d:8","inputs":["x"]}}}
            """, ct);
        Check((await ReceiveAsync(socket, ct)).GetProperty("method").ValueEquals("$/stream/accepted"));
        await SendAsync(socket, FlowItem.Replace("d:7", "d:8", StringComparison.Ordinal), ct);
        Check((await ReceiveAsync(socket, ct)).GetProperty("method").ValueEquals("$/stream/stop"));
        Check((await ReceiveAsync(socket, ct)).GetProperty("result").GetInt32() == 3);
        await SendAsync(socket, """
            {"jsonrpc":"2.0","id":19,"method":"sharplink.stream.open","params":{"method":"IJsonFlow.Record","params":{}},"_meta":{"streams":{"version":1,"call":"d:9","inputs":["x"]}}}
            """, ct);
        Check((await ReceiveAsync(socket, ct)).GetProperty("method").ValueEquals("$/stream/accepted"));
        await SendAsync(socket, FlowItem.Replace("d:7", "d:9", StringComparison.Ordinal), ct);
        Check((await ReceiveAsync(socket, ct)).GetProperty("method").ValueEquals("$/stream/credit"));
        await SendAsync(socket, FlowEnd.Replace("d:7", "d:9", StringComparison.Ordinal), ct);
        Check((await ReceiveAsync(socket, ct)).GetProperty("result").ValueKind == JsonValueKind.Null);
        Check(service.Recorded == 3);
        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "", ct);
    }

    [Test]
    public async Task V5ReverseDuplexYieldsBufferedOutputThenThrowsTheFinalError()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        await using var gateway = PeerGateway();
        gateway.RegisterPeerContract<IJsonFlow>(static _ => true);
        await using var app = await StartPeerHostAsync(gateway, ct);
        using var socket = CreateSocket();
        await socket.ConnectAsync(PeerAddress(app), ct);
        await SendAsync(socket, FlowCapabilities, ct);
        Check((await ReceiveAsync(socket, ct)).GetProperty("id").GetInt32() == 16);
        var peer = (await ConnectedAsync(gateway, ct)).GetProxy<IJsonFlow>();
        await using var reader = peer.Double(ProduceAsync(), ct).GetAsyncEnumerator(ct);
        var first = reader.MoveNextAsync().AsTask();
        var open = await ReceiveAsync(socket, ct);
        var id = CallbackId(open);
        Check(open.GetProperty("_meta").GetProperty("streams").GetProperty("call").ValueEquals("l:1"));
        await SendAsync(socket, """
            {"jsonrpc":"2.0","method":"$/stream/accepted","params":{"call":"l:1","inputCredit":{"x":1}}}
            """, ct);
        Check((await ReceiveAsync(socket, ct)).GetProperty("params").GetProperty("data").GetInt32() == 3);
        Check((await ReceiveAsync(socket, ct)).GetProperty("method").ValueEquals("$/stream/complete"));
        await SendAsync(socket, """
            {"jsonrpc":"2.0","method":"$/stream/item","params":{"call":"l:1","slot":"$out","seq":0,"data":6}}
            """, ct);
        await SendAsync(socket, $$$"""
            {"jsonrpc":"2.0","id":"{{{id}}}","error":{"code":-32003,"message":"offline"}}
            """, ct);
        Check(await first.WaitAsync(ct) && reader.Current == 6);
        await PeerFailureAsync(reader.MoveNextAsync().AsTask(), SharpLinkErrorCode.Unavailable, ct);
        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "", ct);

        static async IAsyncEnumerable<int> ProduceAsync()
        {
            await Task.Yield();
            yield return 3;
        }
    }
}
