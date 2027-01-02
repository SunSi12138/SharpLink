using System.Net;
using System.Net.WebSockets;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using SharpLink.Interop.JsonRpc;
using SharpLink.Schema;

namespace SharpLink.IntegrationTests;

[RpcContract, SharpLinkDiscoverable]
public interface IJsonResponseMetadata : IService
{
    [NonCancellable] ValueTask<int> ReadAsync(SharpLinkCallContextValue context = default);
    [NonCancellable] IAsyncEnumerable<int> ItemsAsync(SharpLinkCallContextValue context = default);
    [NonCancellable] ValueTask AckAsync(SharpLinkCallContextValue context = default);
    [Oneway, NonCancellable] ValueTask NotifyAsync(SharpLinkCallContextValue context = default);
}

public sealed partial class JsonRpcGatewayTests
{
    private const string MetadataLimitError =
        """{"code":-32004,"message":"ResourceExhausted","data":{"code":"ResourceExhausted","detailCode":0}}""";

    [Test]
    public async Task NativePeerFreezesResponseMetadataAndDoesNotExposeAWriterToOneWay()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var pipe = "n5-meta-" + Guid.NewGuid().ToString("N");
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api").Build();
        var service = new MetadataService();
        await using var registered = await server.CreateServiceAsync<IJsonResponseMetadata>(service, Expose.On("api"), ct);
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("peer", pipe).AllowAnonymous("peer").Build();
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var peer = await client.ConnectAsync("peer", ct);
        var proxy = peer.GetProxy<IJsonResponseMetadata>();
        // The service sets empty metadata before the non-empty value and
        // rejects writes for the opposite response shape.
        Check(await proxy.ReadAsync().AsTask().WaitAsync(ct) == 42);
        await proxy.AckAsync().AsTask().WaitAsync(ct);
        ExpectRejectedWrite(() => service.Retained.SetResponseHeaders(service.Private));
        await using var stream = proxy.ItemsAsync().GetAsyncEnumerator(ct);
        Check(await stream.MoveNextAsync() && stream.Current == 42 && !await stream.MoveNextAsync());
        await proxy.NotifyAsync().AsTask().WaitAsync(ct);
        while (!Volatile.Read(ref service.Notified)) await Task.Delay(1, ct);
        Check(peer.IsActive);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RegisteredResponseMetadataValidatesUnaryHeadersLocally(bool oversized)
    {
        var service = new MetadataService(oversized);
        await using var gateway = MetadataGateway(service);
        var reply = await CallAsync(gateway, """{"jsonrpc":"2.0","id":1,"method":"IJsonResponseMetadata.ReadAsync"}""");

        CheckEnvelope(reply, oversized
            ? $$"""{"jsonrpc":"2.0","id":1,"error":{{MetadataLimitError}} }"""
            : """{"jsonrpc":"2.0","id":1,"result":42}""");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RegisteredResponseMetadataValidatesTrailersAfterTheLastItem(bool oversized)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var service = new MetadataService(oversized);
        await using var gateway = MetadataGateway(service);
        await using var app = await StartPeerHostAsync(gateway, ct);
        using var socket = CreateSocket();
        await socket.ConnectAsync(PeerAddress(app), ct);
        await NegotiateOutputAsync(socket, ct);
        await SendAsync(socket, """
            {"jsonrpc":"2.0","id":1,"method":"IJsonResponseMetadata.ItemsAsync","_meta":{"streams":{"version":1,"call":"d:1","inputs":[],"outputCredit":1}}}
            """, ct);
        CheckEnvelope(await ReceiveAsync(socket, ct),
            """{"jsonrpc":"2.0","method":"$/stream/accepted","params":{"call":"d:1","inputCredit":{}}}""");
        CheckEnvelope(await ReceiveAsync(socket, ct),
            """{"jsonrpc":"2.0","method":"$/stream/item","params":{"call":"d:1","slot":"$out","seq":0,"data":42}}""");
        if (!oversized)
            CheckEnvelope(await ReceiveAsync(socket, ct),
                """{"jsonrpc":"2.0","method":"$/stream/complete","params":{"call":"d:1","slot":"$out","count":1}}""");
        CheckEnvelope(await ReceiveAsync(socket, ct), oversized
            ? $$"""{"jsonrpc":"2.0","id":1,"error":{{MetadataLimitError}} }"""
            : """{"jsonrpc":"2.0","id":1,"result":{"call":"d:1","count":1}}""");
        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, ct);
    }

    [Test]
    public async Task RegisteredResponseMetadataKeepsTheHttpBudgetsSeparateAndTheResponsePrivate()
    {
        // One request pair costs 12 + 1 + 1 bytes. The binary response costs 3 + 3 + 8.
        var service = new MetadataService { Private = new(new KeyValuePair<string, string>("tag", "internal")) };
        await using var gateway = new JsonRpcBridgeDispatcher(new JsonRpcBridgeOptions { MaxMetadataBytes = 14 });
        gateway.RegisterService<IJsonResponseMetadata>(service);

        var http = new DefaultHttpContext();
        http.Connection.LocalIpAddress = http.Connection.RemoteIpAddress = IPAddress.Loopback;
        http.Request.Method = "POST";
        http.Request.Headers["X-SharpLink-Meta-a"] = "b";
        using var input = new MemoryStream("""{"jsonrpc":"2.0","id":1,"method":"IJsonResponseMetadata.ReadAsync"}"""u8.ToArray());
        using var output = new MemoryStream();
        http.Request.Body = input;
        http.Response.Body = output;
        await gateway.HandleHttpAsync(http);

        Check(http.Response.StatusCode == 200);
        Check(service.Retained.Metadata is { Count: 1 } metadata && metadata[0] is { Key: "a", Value: "b" });
        Check(!http.Response.Headers.ContainsKey("X-SharpLink-Meta-tag"));
        Check(!http.Response.Headers.ContainsKey("tag"));
        CheckEnvelope(Parse(output.ToArray()), """{"jsonrpc":"2.0","id":1,"result":42}""");
    }

    [Test]
    public async Task RegisteredResponseMetadataClosesUnusedHeadersAndExcludesOneWay()
    {
        var service = new MetadataService();
        await using var gateway = MetadataGateway(service);
        var ack = await CallAsync(gateway, """{"jsonrpc":"2.0","id":1,"method":"IJsonResponseMetadata.AckAsync"}""");
        CheckEnvelope(ack, """{"jsonrpc":"2.0","id":1,"result":null}""");
        // No non-empty write was made, so duplicate detection cannot mask a writer left open.
        Check(service.Retained.SessionId is not null);
        ExpectRejectedWrite(() => service.Retained.SetResponseHeaders(service.Private));

        var notify = await CallAsync(gateway, """{"jsonrpc":"2.0","id":2,"method":"IJsonResponseMetadata.NotifyAsync"}""");
        CheckEnvelope(notify, """{"jsonrpc":"2.0","id":2,"result":null}""");
        Check(service.Notified);
    }

    [Test]
    public async Task RegisteredResponseMetadataClosesWhenCancelledBeforeTheHandlerReturns()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new MetadataService { AckEntered = entered, HeldAck = held.Task };
        await using var gateway = MetadataGateway(service);
        try
        {
            var pending = CallAsync(gateway, """{"jsonrpc":"2.0","id":8,"method":"IJsonResponseMetadata.AckAsync"}""");
            await Task.WhenAny(entered.Task, pending).WaitAsync(guard.Token);
            Check(entered.Task.IsCompletedSuccessfully && !pending.IsCompleted);
            await gateway.HandleMessageAsync(System.Text.Encoding.UTF8.GetBytes(Cancel), guard.Token);
            Check(Error(await pending.WaitAsync(guard.Token)) == -32001);
            ExpectRejectedWrite(() => service.Retained.SetResponseHeaders(service.Private));
        }
        finally { held.TrySetResult(); }
    }

    private static JsonRpcBridgeDispatcher MetadataGateway(MetadataService service)
    {
        // Count, two lengths, three key bytes and six UTF-8 value bytes.
        var gateway = new JsonRpcBridgeDispatcher(new JsonRpcBridgeOptions { MaxMetadataBytes = 12, StreamWindow = 1 });
        gateway.RegisterService<IJsonResponseMetadata>(service);
        return gateway;
    }

    private static void CheckEnvelope(JsonElement actual, string expected)
    {
        using var document = JsonDocument.Parse(expected);
        if (!JsonElement.DeepEquals(actual, document.RootElement))
            throw new InvalidOperationException($"Unexpected JSON-RPC envelope {actual}");
    }

    private static void ExpectRejectedWrite(Action write)
    {
        try { write(); }
        catch (InvalidOperationException) { return; }
        throw new InvalidOperationException("Response metadata write unexpectedly succeeded.");
    }

    private sealed class MetadataService(bool oversized = false) : IJsonResponseMetadata
    {
        internal SharpLinkMetadata Private { get; init; } = new(new KeyValuePair<string, string>("tag", oversized ? "私密!" : "私密"));
        internal SharpLinkCallContextValue Retained;
        internal bool Notified;
        internal TaskCompletionSource? AckEntered;
        internal Task? HeldAck;

        public async ValueTask<int> ReadAsync(SharpLinkCallContextValue context = default)
        {
            await Task.Yield();
            Retained = context;
            ExpectRejectedWrite(() => context.SetResponseTrailers(Private));
            context.SetResponseHeaders(new SharpLinkMetadata());
            context.SetResponseHeaders(Private);
            ExpectRejectedWrite(() => context.SetResponseHeaders(Private));
            return 42;
        }

        public async IAsyncEnumerable<int> ItemsAsync(SharpLinkCallContextValue context = default)
        {
            yield return 42;
            await Task.Yield();
            ExpectRejectedWrite(() => context.SetResponseHeaders(Private));
            context.SetResponseTrailers(new SharpLinkMetadata());
            context.SetResponseTrailers(Private);
            ExpectRejectedWrite(() => context.SetResponseTrailers(Private));
        }

        public ValueTask AckAsync(SharpLinkCallContextValue context = default)
        {
            context.SetResponseHeaders(new SharpLinkMetadata());
            Retained = context;
            AckEntered?.TrySetResult();
            return HeldAck is null ? default : new ValueTask(HeldAck);
        }

        public ValueTask NotifyAsync(SharpLinkCallContextValue context = default)
        {
            Check(context.SessionId is not null);
            ExpectRejectedWrite(() => context.SetResponseHeaders(Private));
            ExpectRejectedWrite(() => context.SetResponseTrailers(Private));
            Notified = true;
            return default;
        }
    }
}
