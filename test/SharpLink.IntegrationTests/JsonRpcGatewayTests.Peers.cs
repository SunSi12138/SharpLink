using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using PeerRpc;
using SharpLink.Interop.JsonRpc;

namespace SharpLink.IntegrationTests;

public sealed partial class JsonRpcGatewayTests
{
    [Test]
    public async Task NativeHubReportsOverBothTransportsUsingTheCallersExactSession()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        var attached = new TaskCompletionSource<IPeerSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        // Link the actual PeerRpc sample, including its unmodified Hub implementation.
        var hub = new Hub();
        var builder = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .AddService<IHub>(hub).RequireAuthentication()
            .UseAuthenticator(Verify("sensor", "device", "report"))
            .UsePeerAuthenticator(Present("hub"))
            .OnPeerConnected(peer => { attached.TrySetResult(peer); });
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = builder.Build();
        hub.Peers = server.Peers;
        await server.StartAsync(ct);
        await using var client = SharpLinkClientBuilder.Create().UseRequestTimeout().UseTcp("127.0.0.1", port)
            .UseAuthenticator(Present("sensor"))
            .UsePeerAuthenticator(Verify("hub", "gateway", "read"))
            .AddService<ISensor>(new Sensor()).Build();
        await client.ConnectAsync(ct);
        var native = await attached.Task.WaitAsync(ct);
        var proxy = client.CreateProxy<IHub>(new RpcProxyOptions
        {
            Metadata = new SharpLinkMetadata(new KeyValuePair<string, string>("batch", "native"))
        });

        await using var gateway = new JsonRpcBridgeDispatcher(new JsonRpcBridgeOptions
        {
            PeerRegistry = server.Peers,
            AdmissionServer = server,
            ExtractCredentials = context => Encoding.UTF8.GetBytes(context.Request.Headers.Authorization.ToString()),
            Authenticator = Verify("Bearer test", "device", "report"),
            EnableSchemaIntrospection = true,
            StreamWindow = 1
        });
        gateway.RegisterService<IHub>(hub);
        gateway.RegisterPeerContract<ISensor>(identity => identity.TenantId == "fleet" && identity.HasScope("report"));
        Check(ReferenceEquals(gateway.Peers, server.Peers));
        await using var app = await StartPeerHostAsync(gateway, ct);
        using var first = CreateSocket();
        using var second = CreateSocket();
        await first.ConnectAsync(PeerAddress(app), ct);
        await second.ConnectAsync(PeerAddress(app), ct);
        await UntilAsync(() => server.Peers.ActiveSessionCount == 3, ct);
        Check(server.Peers.ActivePeerCount == 1 && server.Peers.GetSessions("device").Count == 3);
        Check(await proxy.Service.ReportAsync(ct) == "device native 21,22,23");

        await SendAsync(first, """{"jsonrpc":"2.0","id":1,"method":"sharplink.schema.list"}""", ct);
        var visible = (await ReceiveAsync(first, ct)).GetProperty("result");
        Check(visible.GetArrayLength() == 1 && visible[0].ValueEquals(nameof(IHub)));
        await SendAsync(first, """{"jsonrpc":"2.0","id":2,"method":"ISensor.ReadAsync"}""", ct);
        Check(Error(await ReceiveAsync(first, ct)) == -32601);

        const string report = """
            {"jsonrpc":"2.0","id":3,"method":"IHub.ReportAsync",
             "_meta":{"timeoutMs":10000,"X-SharpLink-Meta-batch":"web","subject":"forged","sessionId":"other"}}
            """;
        await SendAsync(second, report, ct);
        var callback = await ReceiveAsync(second, ct);
        Check(callback.GetProperty("method").ValueEquals("ISensor.ReadAsync"));
        var meta = callback.GetProperty("_meta");
        Check(meta.GetProperty("timeoutMs").GetInt32() is > 0 and <= 10000 && meta.EnumerateObject().Count() == 1);
        var id = CallbackId(callback);
        // A forged reply from a different socket, even with the same subject, cannot win.
        await ReplyAsync(first, id, "42", ct);
        await SendAsync(first, """{"jsonrpc":"2.0","id":4,"method":"sharplink.schema.list"}""", ct);
        Check((await ReceiveAsync(first, ct)).GetProperty("id").GetInt32() == 4);
        await SendAsync(second, "[" + StreamAck(id) + "," + StreamItem(0, 8) + "]", ct);
        var credit = await ReceiveAsync(second, ct);
        Check(credit.GetProperty("method").ValueEquals("$/stream/credit"));
        Check(credit.GetProperty("params").GetProperty("credit").GetInt32() == 1);
        await SendAsync(second, StreamItem(1, 9), ct);
        Check((await ReceiveAsync(second, ct)).GetProperty("method").ValueEquals("$/stream/credit"));
        await SendAsync(second, """{"jsonrpc":"2.0","method":"$/stream/complete","params":{"streamId":"r","count":2}}""", ct);
        Check((await ReceiveAsync(second, ct)).GetProperty("result").GetString() == "device web 8,9");

        await first.CloseAsync(WebSocketCloseStatus.NormalClosure, null, ct);
        await second.CloseAsync(WebSocketCloseStatus.NormalClosure, null, ct);
        await UntilAsync(() => server.Peers.ActiveSessionCount == 1, ct);
        await gateway.DisposeAsync();
        Check(server.Peers.GetSessions("device").Single() == native);
        Check(await proxy.Service.ReportAsync(ct) == "device native 21,22,23");
        await client.StopAsync(ct);
        await server.StopAsync(TimeSpan.FromSeconds(5), ct);

        static ISharpLinkClientAuthenticator Present(string credential)
            => SharpLinkAuthenticator.CreateClient(_ => ValueTask.FromResult<ReadOnlyMemory<byte>>(Encoding.UTF8.GetBytes(credential)));

        static ISharpLinkServerAuthenticator Verify(string expected, string subject, string scope)
            => SharpLinkAuthenticator.CreateServer((request, _) => ValueTask.FromResult(
                Encoding.UTF8.GetString(request.Payload.Span) == expected
                    ? SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext(subject, "fleet", [scope]))
                    : SharpLinkAuthenticationResult.Reject()));
    }

    [Test]
    public async Task ConnectedPeerSupportsUnsolicitedCallsQuotasCancellationAndDrain()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var enabled = true;
        await using var gateway = PeerGateway();
        gateway.RegisterPeerContract<IJsonGateway>(identity => enabled && identity.HasScope("read"), "Client");
        await using var app = await StartPeerHostAsync(gateway, ct);
        using var socket = CreateSocket();
        await socket.ConnectAsync(PeerAddress(app), ct);
        var peer = await ConnectedAsync(gateway, ct);
        var proxy = peer.GetProxy<IJsonGateway>();

        // No inbound JSON message has been sent, so there is no active service scope.
        var first = proxy.AddAsync(20, 22).AsTask();
        var call = await ReceiveAsync(socket, ct);
        Check(call.GetProperty("method").ValueEquals("Client.AddAsync"));
        Check(call.GetProperty("params").GetProperty("left").GetInt32() == 20);
        await PeerFailureAsync(proxy.WaitAsync(ct).AsTask(), SharpLinkErrorCode.ResourceExhausted, ct);
        await ReplyAsync(socket, CallbackId(call), "42", ct);
        Check(await first.WaitAsync(ct) == 42);

        await proxy.NotifyAsync(33);
        var notification = await ReceiveAsync(socket, ct);
        Check(!notification.TryGetProperty("id", out _) && notification.GetProperty("method").ValueEquals("Client.NotifyAsync"));
        enabled = false;
        await PeerFailureAsync(proxy.WaitAsync(ct).AsTask(), SharpLinkErrorCode.AuthorizationDenied, ct);
        enabled = true;

        using var local = new CancellationTokenSource();
        var waiting = proxy.WaitAsync(local.Token).AsTask();
        var cancelled = CallbackId(await ReceiveAsync(socket, ct));
        local.Cancel();
        var cancel = await ReceiveAsync(socket, ct);
        Check(cancel.GetProperty("method").ValueEquals("$/cancelRequest") &&
            cancel.GetProperty("params").GetProperty("id").ValueEquals(cancelled));
        try { await waiting.WaitAsync(ct); throw new InvalidOperationException("Expected call cancellation."); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        await ReplyAsync(socket, cancelled, "9", ct);

        var last = proxy.AddAsync(1, 2).AsTask();
        var request = CallbackId(await ReceiveAsync(socket, ct));
        var drain = peer.InitiateGoAwayAsync(cancellationToken: ct).AsTask();
        Check(peer.State == PeerSessionState.Draining && !drain.IsCompleted && gateway.Peers.ActiveSessionCount == 0);
        await PeerFailureAsync(proxy.WaitAsync(ct).AsTask(), SharpLinkErrorCode.Unavailable, ct);
        await ReplyAsync(socket, request, "3", ct);
        Check(await last.WaitAsync(ct) == 3);
        await drain.WaitAsync(ct);
        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, ct);
        await UntilAsync(() => peer.State == PeerSessionState.Closed, ct);
        await PeerFailureAsync(proxy.WaitAsync(ct).AsTask(), SharpLinkErrorCode.Unavailable, ct);
    }

    [Test]
    public async Task ReverseStreamCreditAndTerminalErrorsStayBoundedAndDisconnectReleasesPendingCalls()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        await using var gateway = PeerGateway();
        gateway.RegisterPeerContract<IJsonGateway>(identity => identity.HasScope("read"));
        await using var app = await StartPeerHostAsync(gateway, ct);
        using var socket = CreateSocket();
        await socket.ConnectAsync(PeerAddress(app), ct);
        var peer = await ConnectedAsync(gateway, ct);
        var proxy = peer.GetProxy<IJsonGateway>();
        await using (var stream = proxy.RangeAsync(2, ct).GetAsyncEnumerator(ct))
        {
            var next = stream.MoveNextAsync().AsTask();
            var id = CallbackId(await ReceiveAsync(socket, ct));
            await SendAsync(socket, "[" + StreamAck(id) + "," + StreamItem(0, 42) + "]", ct);
            Check(await next.WaitAsync(ct) && stream.Current == 42);
            await SendAsync(socket, StreamItem(1, 43), ct);
            // A subsequent request acts as a barrier while the consumer still holds the first item.
            await SendAsync(socket, Add, ct);
            Check(Error(await ReceiveAsync(socket, ct)) == -32601);
            await PeerFailureAsync(stream.MoveNextAsync().AsTask(), SharpLinkErrorCode.ResourceExhausted, ct);
        }

        await using (var stream = proxy.RangeAsync(10, ct).GetAsyncEnumerator(ct))
        {
            var next = stream.MoveNextAsync().AsTask();
            var id = CallbackId(await ReceiveAsync(socket, ct));
            await SendAsync(socket, "[" + StreamAck(id) + "," + StreamItem(0, 11) + "]", ct);
            Check(await next.WaitAsync(ct) && stream.Current == 11);
        }
        Check((await ReceiveAsync(socket, ct)).GetProperty("method").ValueEquals("$/stream/cancel"));

        await using (var stream = proxy.RangeAsync(10, ct).GetAsyncEnumerator(ct))
        {
            var next = stream.MoveNextAsync().AsTask();
            var id = CallbackId(await ReceiveAsync(socket, ct));
            await SendAsync(socket, StreamAck(id), ct);
            await SendAsync(socket, """
                {"jsonrpc":"2.0","method":"$/stream/complete","params":{"streamId":"r","count":0,
                "error":{"code":-32007,"message":"private","data":{"code":"PermissionDenied","detailCode":12}}}}
                """, ct);
            var error = await PeerFailureAsync(next, SharpLinkErrorCode.PermissionDenied, ct);
            Check(error.DetailCode == 12 && !error.Message.Contains("private", StringComparison.Ordinal));
        }
        var pending = proxy.WaitAsync(ct).AsTask();
        _ = await ReceiveAsync(socket, ct);
        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, ct);
        await PeerFailureAsync(pending, SharpLinkErrorCode.Unavailable, ct);
        Check(gateway.Peers.ActiveSessionCount == 0 && peer.State == PeerSessionState.Closed);
    }

    [Test]
    public async Task RegisteringAServiceDoesNotExposePeersWithoutExplicitVerifiedPermission()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var allowed = new SharpLinkAuthenticationContext("device", "fleet", ["read"]);
        await CheckHiddenAsync(allowed, register: false);
        await CheckHiddenAsync(null);
        await CheckHiddenAsync(new SharpLinkAuthenticationContext(scopes: ["read"]));
        await CheckHiddenAsync(new SharpLinkAuthenticationContext("device", "other", ["read"]));
        await CheckHiddenAsync(new SharpLinkAuthenticationContext("device", "fleet"));

        async Task CheckHiddenAsync(SharpLinkAuthenticationContext? identity, bool register = true)
        {
            await using var gateway = new JsonRpcBridgeDispatcher(new JsonRpcBridgeOptions
            {
                Authenticator = SharpLinkAuthenticator.CreateServer((_, _) => ValueTask.FromResult(
                    identity is null ? SharpLinkAuthenticationResult.Success : SharpLinkAuthenticationResult.Authenticate(identity)))
            });
            gateway.RegisterService<IJsonGateway>(new JsonGateway());
            if (register)
                gateway.RegisterPeerContract<ISensor>(facts => facts.TenantId == "fleet" && facts.HasScope("read"));
            await using var app = await StartPeerHostAsync(gateway, ct);
            using var socket = CreateSocket();
            await socket.ConnectAsync(PeerAddress(app), ct);
            await SendAsync(socket, Add, ct);
            Check((await ReceiveAsync(socket, ct)).GetProperty("result").GetInt32() == 42);
            Check(gateway.Peers.ActiveSessionCount == 0 && gateway.Peers.ActivePeerCount == 0);
            await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, ct);
        }
    }

    [Test]
    public async Task TypedRequestsShareLegacyCallbackAndForwardStreamCapacity()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        await using var gateway = PeerGateway();
        gateway.RegisterService<IJsonGateway>(new JsonGateway());
        gateway.RegisterPeerContract<IJsonGateway>(facts => facts.HasScope("read"));
        gateway.RegisterPeerContract<ISensor>(_ => throw new InvalidOperationException("private"));
        await using var app = await StartPeerHostAsync(gateway, ct);
        using var socket = CreateSocket();
        await socket.ConnectAsync(PeerAddress(app), ct);
        var peer = await ConnectedAsync(gateway, ct);
        try
        {
            _ = peer.GetProxy<ISensor>();
            throw new InvalidOperationException("A failing policy must not grant access.");
        }
        catch (SharpLinkException failure) when (failure.Code == SharpLinkErrorCode.AuthorizationDenied) { }
        var proxy = peer.GetProxy<IJsonGateway>();

        await SendAsync(socket, """{"jsonrpc":"2.0","id":1,"method":"IJsonGateway.CallbackAsync"}""", ct);
        var request = await ReceiveAsync(socket, ct);
        Check(request.GetProperty("method").ValueEquals("Client.Apply"));
        await PeerFailureAsync(proxy.WaitAsync(ct).AsTask(), SharpLinkErrorCode.ResourceExhausted, ct);
        await ReplyAsync(socket, CallbackId(request), "42", ct);
        Check((await ReceiveAsync(socket, ct)).GetProperty("result").GetInt32() == 42);

        await SendAsync(socket, """{"jsonrpc":"2.0","id":2,"method":"IJsonGateway.RangeAsync","params":[3]}""", ct);
        var stream = (await ReceiveAsync(socket, ct)).GetProperty("result").GetProperty("streamId").GetString();
        Check((await ReceiveAsync(socket, ct)).GetProperty("method").ValueEquals("$/stream/item"));
        await using (var reverse = proxy.RangeAsync(1, ct).GetAsyncEnumerator(ct))
            await PeerFailureAsync(reverse.MoveNextAsync().AsTask(), SharpLinkErrorCode.ResourceExhausted, ct);
        await SendAsync(socket, $$$"""{"jsonrpc":"2.0","method":"$/stream/cancel","params":{"streamId":"{{{stream}}}"}}""", ct);
        Check((await ReceiveAsync(socket, ct)).GetProperty("method").ValueEquals("$/stream/complete"));
        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, ct);
    }

    [Test]
    public async Task ReverseCreditQueuedBehindAWriteCannotBeSpentAndElapsedParentsNeverSend()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var gateway = PeerGateway();
        gateway.RegisterPeerContract<ISensor>(facts => facts.HasScope("read"));
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var frames = new List<JsonElement>();
        var identity = new SharpLinkAuthenticationContext("device", "fleet", ["read"]);
        var session = new JsonRpcBridgeDispatcher.Session(gateway, "delayed", identity, send: (message, token) =>
        {
            frames.Add(Parse(message));
            return frames.Count == 2 ? new ValueTask(resume.Task.WaitAsync(token)) : ValueTask.CompletedTask;
        });

        await session.RunAsync(DriveAsync, guard.Token);
        Check(frames.Count == 2 && gateway.Peers.ActiveSessionCount == 0);

        async ValueTask<byte[]?> DriveAsync(CancellationToken token)
        {
            var proxy = (await ConnectedAsync(gateway, token)).GetProxy<ISensor>();
            var clock = new SharpLink.UnitTests.Runtime.ManualTimeProvider();
            var parent = new SharpLinkParentDeadline(RpcDeadline.Create(TimeSpan.FromSeconds(1), clock), clock);
            var expired = proxy.ReadAsync(token, parent);
            clock.Advance(TimeSpan.FromSeconds(2));
            await using (var late = expired.GetAsyncEnumerator(token))
                await PeerFailureAsync(late.MoveNextAsync().AsTask(), SharpLinkErrorCode.DeadlineExceeded, token);
            Check(frames.Count == 0);

            await using var active = proxy.ReadAsync(token).GetAsyncEnumerator(token);
            var first = active.MoveNextAsync().AsTask();
            var ack = StreamAck(CallbackId(frames.Single()));
            await session.DispatchAsync(Encoding.UTF8.GetBytes("[" + ack + "," + StreamItem(0, 3) + "]"), token);
            Check(await first.WaitAsync(token) && active.Current == 3);
            var blocked = session.SendAsync("{}"u8.ToArray(), token).AsTask();
            Task<bool> next;
            try
            {
                next = active.MoveNextAsync().AsTask();
                Check(!blocked.IsCompleted && !next.IsCompleted && frames.Count == 2);
                await session.DispatchAsync(Encoding.UTF8.GetBytes(StreamItem(1, 4)), token);
            }
            finally { resume.TrySetResult(); }
            await blocked.WaitAsync(token);
            await PeerFailureAsync(next, SharpLinkErrorCode.ResourceExhausted, token);
            return null;
        }
    }

    private static JsonRpcBridgeDispatcher PeerGateway(int capacity = 1) => new(new JsonRpcBridgeOptions
    {
        Authenticator = SharpLinkAuthenticator.CreateServer((_, _) => ValueTask.FromResult(
            SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext("device", "fleet", ["read"])))),
        MaxPendingCallbacks = capacity,
        MaxActiveStreams = capacity,
        StreamWindow = 1
    });

    private static async Task<WebApplication> StartPeerHostAsync(JsonRpcBridgeDispatcher gateway, CancellationToken token)
    {
        var app = WebApplication.CreateSlimBuilder().Build();
        app.Urls.Add("http://127.0.0.1:0");
        app.UseWebSockets();
        app.MapSharpLinkJsonRpc(gateway);
        await app.StartAsync(token);
        return app;
    }

    private static Uri PeerAddress(WebApplication app)
        => new UriBuilder(app.Urls.Single()) { Scheme = "ws", Path = "/rpc/ws" }.Uri;

    private static async Task<IPeerSession> ConnectedAsync(JsonRpcBridgeDispatcher gateway, CancellationToken ct)
    {
        await UntilAsync(() => gateway.Peers.ActiveSessionCount == 1, ct);
        Check(gateway.Peers.TryGetSession("device", out var peer));
        Check(peer is { IsBidirectionalEnabled: true, TransportRole: PeerTransportRole.Listener });
        Check(gateway.Peers.TryGetSessionById(peer!.SessionId, out var located) && located == peer);
        return peer;
    }

    private static async Task UntilAsync(Func<bool> predicate, CancellationToken ct)
    {
        while (!predicate()) await Task.Delay(5, ct);
    }

    private static async Task<SharpLinkException> PeerFailureAsync(Task call, SharpLinkErrorCode code, CancellationToken ct)
    {
        try { await call.WaitAsync(ct); }
        catch (SharpLinkException error) when (error.Code == code) { return error; }
        throw new InvalidOperationException($"Expected {code}.");
    }

    private static string CallbackId(JsonElement message)
    {
        var id = message.GetProperty("id").GetString()!;
        Check(id.StartsWith("s:", StringComparison.Ordinal));
        return id;
    }

    private static Task ReplyAsync(ClientWebSocket socket, string id, string result, CancellationToken ct)
        => SendAsync(socket, $$"""{"jsonrpc":"2.0","id":"{{id}}","result":{{result}} }""", ct);

    private static string StreamAck(string id)
        => $$$"""{"jsonrpc":"2.0","id":"{{{id}}}","result":{"streamId":"r"}}""";

    private static string StreamItem(int sequence, int value)
        => $$$"""{"jsonrpc":"2.0","method":"$/stream/item","params":{"streamId":"r","seq":{{{sequence}}},"data":{{{value}}} }}""";
}
