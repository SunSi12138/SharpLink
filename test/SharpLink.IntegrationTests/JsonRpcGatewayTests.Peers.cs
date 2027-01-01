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
            .OnPeerConnected(attached.CapturePeer);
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
        await NegotiateOutputAsync(second, ct);
        await SendAsync(second, report, ct);
        var callback = await ReceiveAsync(second, ct);
        Check(callback.GetProperty("method").ValueEquals("ISensor.ReadAsync"));
        var meta = callback.GetProperty("_meta");
        Check(meta.GetProperty("timeoutMs").GetInt32() is > 0 and <= 10000 && meta.EnumerateObject().Count() == 2);
        var output = ReadReverseOutput(callback);
        // A forged reply from a different socket, even with the same subject, cannot win.
        await ReplyAsync(first, output.Id, "42", ct);
        await SendAsync(first, "[" + output.Accepted + "," + output.Item(0, "999") + "]", ct);
        await SendAsync(first, """{"jsonrpc":"2.0","id":4,"method":"sharplink.schema.list"}""", ct);
        Check((await ReceiveAsync(first, ct)).GetProperty("id").GetInt32() == 4);
        await SendAsync(second, "[" + output.Accepted + "," + output.Item(0, "8") + "]", ct);
        output.CheckCredit(await ReceiveAsync(second, ct));
        await SendAsync(second, output.Item(1, "9"), ct);
        output.CheckCredit(await ReceiveAsync(second, ct));
        await SendAsync(second, output.Finish(2), ct);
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
        await NegotiateOutputAsync(socket, ct);
        await using (var stream = proxy.RangeAsync(2, ct).GetAsyncEnumerator(ct))
        {
            var next = stream.MoveNextAsync().AsTask();
            var output = ReadReverseOutput(await ReceiveAsync(socket, ct));
            await SendAsync(socket, "[" + output.Accepted + "," + output.Item(0, "42") + "]", ct);
            Check(await next.WaitAsync(ct) && stream.Current == 42);
            await SendAsync(socket, output.Item(1, "43"), ct);
            // A subsequent request acts as a barrier while the consumer still holds the first item.
            await SendAsync(socket, Add, ct);
            var first = await ReceiveAsync(socket, ct);
            var second = await ReceiveAsync(socket, ct);
            // The notification failure and the independent unary reply can race on the writer.
            bool cancelledFirst = first.TryGetProperty("method", out _);
            output.CheckCancel(cancelledFirst ? first : second);
            Check(Error(cancelledFirst ? second : first) == -32601);
            await PeerFailureAsync(stream.MoveNextAsync().AsTask(), SharpLinkErrorCode.InvalidArgument, ct);
        }

        ReverseOutput abandoned;
        await using (var stream = proxy.RangeAsync(10, ct).GetAsyncEnumerator(ct))
        {
            var next = stream.MoveNextAsync().AsTask();
            abandoned = ReadReverseOutput(await ReceiveAsync(socket, ct));
            await SendAsync(socket, "[" + abandoned.Accepted + "," + abandoned.Item(0, "11") + "]", ct);
            Check(await next.WaitAsync(ct) && stream.Current == 11);
        }
        abandoned.CheckCancel(await ReceiveAsync(socket, ct));

        await using (var stream = proxy.RangeAsync(10, ct).GetAsyncEnumerator(ct))
        {
            var next = stream.MoveNextAsync().AsTask();
            var output = ReadReverseOutput(await ReceiveAsync(socket, ct));
            await SendAsync(socket, output.Accepted, ct);
            await SendAsync(socket, $$$$"""
                {"jsonrpc":"2.0","id":"{{{{output.Id}}}}","error":{"code":-32007,"message":"private",
                "data":{"code":"PermissionDenied","detailCode":12}}}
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

        await NegotiateOutputAsync(socket, ct);
        await SendAsync(socket, """
            {"jsonrpc":"2.0","id":2,"method":"IJsonGateway.RangeAsync","params":[3],
                "_meta":{"streams":{"version":1,"call":"d:1","inputs":[],"outputCredit":1}}}
            """, ct);
        CheckAcceptedOutput(await ReceiveAsync(socket, ct), "d:1");
        Check(OutputParams(await ReceiveAsync(socket, ct), "item", "d:1").GetProperty("seq").GetInt32() == 0);
        await using (var reverse = proxy.RangeAsync(1, ct).GetAsyncEnumerator(ct))
            await PeerFailureAsync(reverse.MoveNextAsync().AsTask(), SharpLinkErrorCode.ResourceExhausted, ct);
        await SendAsync(socket, """{"jsonrpc":"2.0","method":"$/stream/cancel","params":{"call":"d:1"}}""", ct);
        var terminal = await ReceiveAsync(socket, ct);
        Check(terminal.GetProperty("id").GetInt32() == 2 && Error(terminal) == -32001);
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
        Check(frames.Count == 3 && gateway.Peers.ActiveSessionCount == 0);
        ReadReverseOutput(frames[0]).CheckCancel(frames[2]);

        async ValueTask<byte[]?> DriveAsync(CancellationToken token)
        {
            await NegotiateOutputAsync(session, token);
            var proxy = (await ConnectedAsync(gateway, token)).GetProxy<ISensor>();
            var clock = new SharpLink.UnitTests.Runtime.ManualTimeProvider();
            var parent = new SharpLinkParentDeadline(RpcDeadline.Create(TimeSpan.FromSeconds(1), clock), clock);
            var other = new SharpLinkAuthenticationContext("device", "elsewhere", ["read"]);
            var scoped = new SharpLinkParentDeadline(parent.Deadline with { Origin = new(other, clock) }, clock);
            await using (var denied = proxy.ReadAsync(token, scoped).GetAsyncEnumerator(token))
                await PeerFailureAsync(denied.MoveNextAsync().AsTask(), SharpLinkErrorCode.AuthorizationDenied, token);
            Check(frames.Count == 0);
            var expired = proxy.ReadAsync(token, parent);
            clock.Advance(TimeSpan.FromSeconds(2));
            await using (var late = expired.GetAsyncEnumerator(token))
                await PeerFailureAsync(late.MoveNextAsync().AsTask(), SharpLinkErrorCode.DeadlineExceeded, token);
            Check(frames.Count == 0);

            await using var active = proxy.ReadAsync(token).GetAsyncEnumerator(token);
            var first = active.MoveNextAsync().AsTask();
            var output = ReadReverseOutput(frames.Single());
            var batch = "[" + output.Accepted + "," + output.Item(0, "3") + "]";
            Check(await session.DispatchAsync(Encoding.UTF8.GetBytes(batch), token) is null);
            Check(await first.WaitAsync(token) && active.Current == 3);
            var blocked = session.SendAsync("{}"u8.ToArray(), token).AsTask();
            Task<bool> next;
            try
            {
                next = active.MoveNextAsync().AsTask();
                Check(!blocked.IsCompleted && !next.IsCompleted && frames.Count == 2);
                Check(await session.DispatchAsync(Encoding.UTF8.GetBytes(output.Item(1, "4")), token) is null);
            }
            finally { resume.TrySetResult(); }
            await blocked.WaitAsync(token);
            await PeerFailureAsync(next, SharpLinkErrorCode.InvalidArgument, token);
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

    private static async Task NegotiateOutputAsync(ClientWebSocket socket, CancellationToken ct)
    {
        await SendAsync(socket, FlowCapabilities, ct);
        CheckOutputCapabilities(await ReceiveAsync(socket, ct));
    }

    private static async Task NegotiateOutputAsync(JsonRpcBridgeDispatcher.Session session, CancellationToken ct)
    {
        var bytes = await session.DispatchAsync(Encoding.UTF8.GetBytes(FlowCapabilities), ct);
        CheckOutputCapabilities(Parse(bytes!));
    }

    private static void CheckOutputCapabilities(JsonElement frame)
    {
        Check(frame.GetProperty("id").GetInt32() == 16);
        var limits = frame.GetProperty("result");
        var extensions = limits.GetProperty("extensions");
        Check(extensions.GetArrayLength() == 1 && extensions[0].ValueEquals("streams/1"));
        Check(limits.GetProperty("window").GetInt32() == 1 &&
            limits.GetProperty("maxActiveStreams").GetInt32() is > 0 and <= 4 &&
            limits.GetProperty("maxItemBytes").GetInt32() is > 0 and <= 4096);
    }

    private static void CheckAcceptedOutput(JsonElement frame, string call)
    {
        Check(!frame.TryGetProperty("id", out _) && frame.GetProperty("method").ValueEquals("$/stream/accepted"));
        var parameters = frame.GetProperty("params");
        Check(parameters.GetProperty("call").ValueEquals(call) &&
            !parameters.GetProperty("inputCredit").EnumerateObject().Any());
    }

    private static JsonElement OutputParams(JsonElement frame, string action, string call)
    {
        Check(!frame.TryGetProperty("id", out _) && frame.GetProperty("method").ValueEquals("$/stream/" + action));
        var parameters = frame.GetProperty("params");
        Check(parameters.GetProperty("call").ValueEquals(call) && parameters.GetProperty("slot").ValueEquals("$out"));
        return parameters;
    }

    private static void CheckOutputResult(JsonElement frame, int id, string call, int count)
    {
        Check(frame.GetProperty("id").GetInt32() == id && !frame.TryGetProperty("error", out _));
        var result = frame.GetProperty("result");
        Check(result.GetProperty("call").ValueEquals(call) && result.GetProperty("count").GetInt32() == count);
    }

    private static ReverseOutput ReadReverseOutput(JsonElement request)
    {
        var id = CallbackId(request);
        var descriptor = request.GetProperty("_meta").GetProperty("streams");
        var call = descriptor.GetProperty("call").GetString()!;
        Check(call.StartsWith("l:", StringComparison.Ordinal) && call.Length > 2 && call[2] != '0' &&
            long.TryParse(call.AsSpan(2), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var ordinal) && ordinal > 0);
        Check(descriptor.GetProperty("version").GetInt32() == 1 &&
            descriptor.GetProperty("inputs").GetArrayLength() == 0 &&
            descriptor.GetProperty("outputCredit").GetInt32() == 1);
        return new(id, call);
    }

    private readonly record struct ReverseOutput(string Id, string Call)
    {
        internal string Accepted
            => $$$"""{"jsonrpc":"2.0","method":"$/stream/accepted","params":{"call":"{{{Call}}}","inputCredit":{} }}""";

        internal string Item(int seq, string data)
            => $$$"""{"jsonrpc":"2.0","method":"$/stream/item","params":{"call":"{{{Call}}}","slot":"$out","seq":{{{seq}}},"data":{{{data}}} }}""";

        internal string Complete(int count)
            => $$$"""{"jsonrpc":"2.0","method":"$/stream/complete","params":{"call":"{{{Call}}}","slot":"$out","count":{{{count}}} }}""";

        internal string Result(int count)
            => $$$"""{"jsonrpc":"2.0","id":"{{{Id}}}","result":{"call":"{{{Call}}}","count":{{{count}}} }}""";

        internal string Finish(int count) => "[" + Complete(count) + "," + Result(count) + "]";

        internal void CheckCredit(JsonElement frame)
            => Check(OutputParams(frame, "credit", Call).GetProperty("credit").GetInt32() == 1);

        internal void CheckCancel(JsonElement frame)
            => Check(frame.GetProperty("method").ValueEquals("$/cancelRequest") &&
                frame.GetProperty("params").GetProperty("id").ValueEquals(Id));
    }
}
