using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using SharpLink.Interop.JsonRpc;
using SharpLink.Schema;

namespace SharpLink.IntegrationTests;

[RpcContract, SharpLinkDiscoverable(Version = "4")]
public interface IJsonGateway : IService
{
    [NonCancellable]
    ValueTask<int> AddAsync(int left, int right);

    [NonCancellable]
    ValueTask<string> LabelAsync(string value, int number, SharpLinkCallContextValue context = default);

    [Oneway, NonCancellable]
    ValueTask NotifyAsync(int value);

    ValueTask<int> WaitAsync(CancellationToken cancellationToken);
    ValueTask<int> CallbackAsync(CancellationToken cancellationToken);
    IAsyncEnumerable<int> RangeAsync(int count, CancellationToken cancellationToken);
}

[RpcService]
public sealed class JsonGateway : IJsonGateway
{
    internal readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal int Observed;
    internal TaskCompletionSource<string>? HeldLabel;

    public ValueTask<int> AddAsync(int left, int right) => ValueTask.FromResult(left + right);

    public ValueTask<string> LabelAsync(string value, int number, SharpLinkCallContextValue context = default)
    {
        if (HeldLabel is not { } held)
            return ValueTask.FromResult($"{value}/{number}/{context.Authentication?.Subject}/{context.Metadata?[0].Value}");
        Started.TrySetResult();
        return new ValueTask<string>(held.Task);
    }

    public ValueTask NotifyAsync(int value)
    {
        Interlocked.Exchange(ref Observed, value);
        return ValueTask.CompletedTask;
    }

    public async ValueTask<int> WaitAsync(CancellationToken cancellationToken)
    {
        Started.TrySetResult();
        await Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, cancellationToken);
        return 0;
    }

    public async ValueTask<int> CallbackAsync(CancellationToken cancellationToken)
    {
        var reply = await JsonRpcPeer.Current.InvokeAsync("Client.Apply", "[20,22]"u8.ToArray(), cancellationToken);
        return reply.GetInt32();
    }

    public async IAsyncEnumerable<int> RangeAsync(int count,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        for (var index = 0; index < count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return index;
            await Task.Yield();
        }
    }
}

[NotInParallel]
public sealed class JsonRpcGatewayTests
{
    private const string Add = """{"jsonrpc":"2.0","id":1,"method":"IJsonGateway.AddAsync","params":[19,23]}""";
    private const string Label = """
        {"jsonrpc":"2.0","id":2,"method":"IJsonGateway.LabelAsync","params":{"number":7,"value":"abc"}}
        """;
    private const string Notify = """{"jsonrpc":"2.0","method":"IJsonGateway.NotifyAsync","params":[35]}""";
    private const string Wait = """{"jsonrpc":"2.0","id":8,"method":"IJsonGateway.WaitAsync"}""";
    private const string Cancel = """{"jsonrpc":"2.0","method":"$/cancelRequest","params":{"id":8}}""";
    private const string Schema = """{"jsonrpc":"2.0","id":5,"method":"sharplink.schema.get","params":{"contract":"IJsonGateway"}}""";

    [Test]
    public async Task AdmissionAndCancellationMustRetainTheOriginalIdOwner()
    {
        var service = new JsonGateway();
        await using var gateway = new JsonRpcBridgeDispatcher(new JsonRpcBridgeOptions
        {
            ConfigureAdmission = static options => options.Global.UseConcurrency(1)
        });
        gateway.RegisterService<IJsonGateway>(service);
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var active = gateway.HandleMessageAsync(Encoding.UTF8.GetBytes(Wait), guard.Token).AsTask();
        await service.Started.Task.WaitAsync(guard.Token);
        try
        {
            var duplicate = await CallAsync(gateway, Wait);
            Check(Error(duplicate) == -32600);
            var rejected = await CallAsync(gateway, Add);
            Check(Error(rejected) == -32004);
            Check(rejected.GetProperty("error").GetProperty("data").GetProperty("detailCode").GetInt32()
                == SharpLinkErrorDetails.ResourceExhausted.AdmissionConcurrency);
        }
        finally { await gateway.HandleMessageAsync(Encoding.UTF8.GetBytes(Cancel)); }
        Check(Error(Parse((await active.WaitAsync(guard.Token))!)) == -32001);
        await CheckAdmissionReleasedAsync(gateway, guard.Token);
        Check(Error(await CallAsync(gateway, Schema)) == -32601);
        Check(Error(await CallAsync(gateway, "{")) == -32700);
        Check(Error(await CallAsync(gateway, """{"jsonrpc":2,"id":1,"method":"bad"}""")) == -32600);
        Check(Error(await CallAsync(gateway, """
            {"jsonrpc":"2.0","id":3,"method":"IJsonGateway.WaitAsync","_meta":{"timeoutMs":20}}
            """)) == -32002);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task NonCancellableServiceMustKeepAdmissionUntilLateFault(bool deadline)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var held = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new JsonGateway { HeldLabel = held };
        await using var gateway = new JsonRpcBridgeDispatcher(new JsonRpcBridgeOptions
        {
            ConfigureAdmission = static options => options.Global.UseConcurrency(1)
        });
        gateway.RegisterService<IJsonGateway>(service);
        try
        {
            var request = deadline ? Label.Insert(1, "\"_meta\":{\"timeoutMs\":250},") : Label;
            var active = gateway.HandleMessageAsync(Encoding.UTF8.GetBytes(request), guard.Token).AsTask();
            await service.Started.Task.WaitAsync(guard.Token);
            if (!deadline)
                await gateway.HandleMessageAsync("""{"jsonrpc":"2.0","method":"$/cancelRequest","params":{"id":2}}"""u8.ToArray());
            var terminal = Parse((await active.WaitAsync(guard.Token))!);
            Check(Error(terminal) == (deadline ? -32002 : -32001));
            Check(Error(await CallAsync(gateway, Add)) == -32004);
        }
        finally { held.TrySetException(new InvalidOperationException("Late user error.")); }
        await CheckAdmissionReleasedAsync(gateway, guard.Token);
    }

    private static async Task CheckAdmissionReleasedAsync(JsonRpcBridgeDispatcher gateway, CancellationToken token)
    {
        while (true)
        {
            var reply = await CallAsync(gateway, Add);
            if (reply.TryGetProperty("result", out var result))
            {
                Check(result.GetInt32() == 42);
                return;
            }
            Check(Error(reply) == -32004);
            await Task.Delay(10, token);
        }
    }

    [Test]
    [Arguments(1)]
    [Arguments(2)]
    public async Task BatchCancellationShouldBypassBothExecutionAndAdmissionQueues(int concurrency)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var service = new JsonGateway();
        await using var gateway = new JsonRpcBridgeDispatcher(new JsonRpcBridgeOptions
        {
            MaxConcurrentRequests = concurrency,
            ConfigureAdmission = static options =>
            {
                options.Global.UseConcurrency(1);
                options.QueueOneWayCalls = true;
                options.MaxQueuedCalls = 2;
                // Fits the individual Add and Notify calls, but not the entire batch.
                options.MaxQueuedBytes = 160;
                options.MaxQueueDelay = TimeSpan.FromSeconds(5);
            }
        });
        gateway.RegisterService<IJsonGateway>(service);
        var payload = Encoding.UTF8.GetBytes($"[{Wait},{Add},{Cancel},{Notify}]");
        var result = Parse((await gateway.HandleMessageAsync(payload, guard.Token).AsTask().WaitAsync(guard.Token))!);
        Check(result.GetArrayLength() == 2);
        Check(result[0].GetProperty("id").GetInt32() == 8 && Error(result[0]) == -32001);
        Check(result[1].GetProperty("result").GetInt32() == 42 && service.Observed == 35);
    }

    [Test]
    public async Task BatchOverflowShouldPreserveIdsAndContinueExecutingNotifications()
    {
        var service = new JsonGateway();
        await using var gateway = new JsonRpcBridgeDispatcher(new JsonRpcBridgeOptions { MaxJsonPayloadBytes = 640 });
        gateway.RegisterService<IJsonGateway>(service);
        // The JSON encoder escapes each angle bracket, so the two valid replies together exceed 640 bytes.
        var first = Label.Replace("abc", new string('<', 60), StringComparison.Ordinal);
        var second = first.Replace("\"id\":2", "\"id\":3", StringComparison.Ordinal);
        var request = Encoding.UTF8.GetBytes($"[{first},{second},{Notify},{Add}]");
        var response = await gateway.HandleMessageAsync(request);
        Check(response is { Length: <= 640 });
        var replies = Parse(response!);
        Check(replies.GetArrayLength() == 3);
        Check(replies[0].GetProperty("id").GetInt32() == 2 && replies[0].TryGetProperty("result", out _));
        Check(replies[1].GetProperty("id").GetInt32() == 3 && Error(replies[1]) == -32004);
        Check(replies[2].GetProperty("result").GetInt32() == 42 && service.Observed == 35);
    }

    [Test]
    public async Task DiscoveryPolicyAndMetadataLimitsShouldApplyBeforeServiceExecution()
    {
        var service = new JsonGateway();
        await using var gateway = new JsonRpcBridgeDispatcher(new JsonRpcBridgeOptions
        {
            EnableSchemaIntrospection = true,
            CanDiscover = static (_, name) => name != nameof(IJsonGateway),
            Authorize = static (_, method) => method != "IJsonGateway.NotifyAsync",
            MaxMetadataBytes = 16
        });
        gateway.RegisterService<IJsonGateway>(service);
        var list = await CallAsync(gateway, """{"jsonrpc":"2.0","id":1,"method":"sharplink.schema.list"}""");
        Check(list.GetProperty("result").GetArrayLength() == 0);
        Check(Error(await CallAsync(gateway, Schema)) == -32601);
        Check(await gateway.HandleMessageAsync(Encoding.UTF8.GetBytes(Notify)) is null);
        Check(service.Observed == 0);
        Check(Error(await CallAsync(gateway, """
            {"jsonrpc":"2.0","id":1,"method":"IJsonGateway.NotifyAsync","params":[10]}
            """)) == -32007);
        Check(Error(await CallAsync(gateway, """
            {"jsonrpc":"2.0","id":2,"method":"IJsonGateway.AddAsync","params":[1,2],"_meta":{"X-SharpLink-Meta-Tag":"large"}}
            """)) == -32004);
        Check(Error(await CallAsync(gateway, """
            {"jsonrpc":"2.0","id":3,"method":"IJsonGateway.AddAsync","params":{"left":1}}
            """)) == -32602);
        Check(Error(await CallAsync(gateway, """
            {"jsonrpc":"2.0","id":"s:1","method":"IJsonGateway.AddAsync","params":[19,23]}
            """)) == -32600);

        var local = new DefaultHttpContext();
        local.Connection.LocalIpAddress = IPAddress.Loopback;
        local.Connection.RemoteIpAddress = IPAddress.Loopback;
        local.Request.Method = "POST";
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(Schema));
        using var output = new MemoryStream();
        local.Request.Body = input;
        local.Response.Body = output;
        await gateway.HandleHttpAsync(local);
        Check(Error(Parse(output.ToArray())) == -32005);
    }

    [Test]
    public async Task NetworkEntryMustRejectMissingTlsAndKeepEachConnectionIsolated()
    {
        var service = new JsonGateway();
        await using var gateway = new JsonRpcBridgeDispatcher(new JsonRpcBridgeOptions
        {
            EnableSchemaIntrospection = true,
            MaxConcurrentRequests = 2,
            MaxActiveStreams = 1,
            StreamWindow = 1,
            MaxJsonPayloadBytes = 8192,
            ExtractCredentials = static context => Encoding.UTF8.GetBytes(context.Request.Headers.Authorization.ToString()),
            Authenticator = SharpLinkAuthenticator.CreateServer(static (request, _) => ValueTask.FromResult(
                request.Payload.Span.SequenceEqual("Bearer test"u8)
                    ? SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext("alice"))
                    : SharpLinkAuthenticationResult.Reject()))
        });
        gateway.RegisterService<IJsonGateway>(service);
        var remote = new DefaultHttpContext();
        remote.Connection.RemoteIpAddress = IPAddress.Parse("192.0.2.2");
        remote.Request.Method = "POST";
        remote.Request.Headers.Authorization = "Bearer test";
        await gateway.HandleHttpAsync(remote);
        Check(remote.Response.StatusCode == 401);

        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = guard.Token;
        await using var app = WebApplication.CreateSlimBuilder().Build();
        app.Urls.Add("http://127.0.0.1:0");
        app.UseWebSockets();
        app.MapSharpLinkJsonRpc(gateway);
        await app.StartAsync(token);
        var address = new Uri(app.Urls.Single());
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = address };
        using (var rejected = await PostAsync(Add))
        {
            Check(rejected.StatusCode == HttpStatusCode.Unauthorized);
            Check(Error(Parse(await rejected.Content.ReadAsByteArrayAsync(token))) == -32005);
        }
        http.DefaultRequestHeaders.Add("Authorization", "Bearer test");
        http.DefaultRequestHeaders.Add("X-SharpLink-Meta-Tag", "trace");
        using (var response = await PostAsync($"[{Add},{Notify},{Label}]"))
        {
            var result = Parse(await response.Content.ReadAsByteArrayAsync(token));
            Check(result.GetArrayLength() == 2 && result[0].GetProperty("result").GetInt32() == 42);
            Check(result[1].GetProperty("result").GetString() == "abc/7/alice/trace" && service.Observed == 35);
        }
        using (var noContent = await PostAsync(Notify)) Check(noContent.StatusCode == HttpStatusCode.NoContent);
        using (var tooLarge = await PostAsync(new string('x', 8193)))
            Check(tooLarge.StatusCode == HttpStatusCode.RequestEntityTooLarge);
        using (var response = await PostAsync(Schema))
        {
            var result = Parse(await response.Content.ReadAsByteArrayAsync(token)).GetProperty("result");
            var schema = SharpLinkSchemaCodec.Decode(Encoding.UTF8.GetBytes(result.GetRawText()));
            Check(schema.Version == "4" && schema.Types.Count > 0 && schema.Methods.Count == 6);
            Check(schema.Methods.Single(m => m.Name == "RangeAsync").Kind == SchemaMethodKind.ServerStream);
        }

        var uri = new UriBuilder(address) { Scheme = "ws", Path = "/rpc/ws" }.Uri;
        using var denied = CreateSocket();
        denied.Options.SetRequestHeader("Origin", "https://untrusted.example");
        try
        {
            await denied.ConnectAsync(uri, token);
            throw new InvalidOperationException("Unexpected WebSocket origin accepted.");
        }
        catch (WebSocketException) { }

        using var socket = CreateSocket();
        using var other = CreateSocket();
        await socket.ConnectAsync(uri, token);
        await other.ConnectAsync(uri, token);
        await SendAsync(socket, Wait, token);
        await service.Started.Task.WaitAsync(token);
        await SendAsync(other, Cancel, token);
        await SendAsync(other, Add, token);
        Check((await ReceiveAsync(other, token)).GetProperty("result").GetInt32() == 42);

        await SendAsync(socket, """{"jsonrpc":"2.0","id":3,"method":"IJsonGateway.CallbackAsync"}""", token);
        var callback = await ReceiveAsync(socket, token);
        Check(callback.GetProperty("method").GetString() == "Client.Apply");
        var callbackId = callback.GetProperty("id").GetString()!;
        Check(callbackId.StartsWith("s:", StringComparison.Ordinal));
        await SendAsync(socket, $$"""{"jsonrpc":"2.0","id":"{{callbackId}}","result":42}""", token);
        Check((await ReceiveAsync(socket, token)).GetProperty("result").GetInt32() == 42);
        foreach (var code in new[] { -32600, -32700, -32603 })
        {
            await SendAsync(socket, """{"jsonrpc":"2.0","id":3,"method":"IJsonGateway.CallbackAsync"}""", token);
            var request = await ReceiveAsync(socket, token);
            var id = request.GetProperty("id").GetString();
            await SendAsync(socket, $$$"""{"jsonrpc":"2.0","id":"{{{id}}}","error":{"code":{{{code}}},"message":"peer"}}""", token);
            var error = (await ReceiveAsync(socket, token)).GetProperty("error");
            Check(error.GetProperty("data").GetProperty("code").GetString() ==
                (code == -32603 ? "Internal" : "ProtocolViolation"));
        }
        await SendAsync(socket, Cancel, token);
        Check(Error(await ReceiveAsync(socket, token)) == -32001);

        await SendAsync(socket, """{"jsonrpc":"2.0","id":4,"method":"IJsonGateway.RangeAsync","params":[4]}""", token);
        var open = await ReceiveAsync(socket, token);
        var stream = open.GetProperty("result").GetProperty("streamId").GetString();
        var first = await ReceiveAsync(socket, token);
        Check(first.GetProperty("method").GetString() == "$/stream/item" &&
            first.GetProperty("params").GetProperty("seq").GetInt32() == 0);
        await SendAsync(socket, """{"jsonrpc":"2.0","method":"$/cancelRequest","params":{"id":4}}""", token);
        await SendAsync(socket, """{"jsonrpc":"2.0","id":4,"method":"IJsonGateway.AddAsync","params":[20,22]}""", token);
        var reused = await ReceiveAsync(socket, token);
        Check(reused.GetProperty("id").GetInt32() == 4 && reused.GetProperty("result").GetInt32() == 42);
        await SendAsync(socket, """{"jsonrpc":"2.0","id":5,"method":"IJsonGateway.RangeAsync","params":[1]}""", token);
        Check(Error(await ReceiveAsync(socket, token)) == -32004);
        await SendAsync(socket, $$$"""{"jsonrpc":"2.0","method":"$/stream/credit","params":{"streamId":"{{{stream}}}","credit":1}}""", token);
        Check((await ReceiveAsync(socket, token)).GetProperty("params").GetProperty("data").GetInt32() == 1);
        await SendAsync(socket, $$$"""{"jsonrpc":"2.0","method":"$/stream/cancel","params":{"streamId":"{{{stream}}}"}}""", token);
        var complete = await ReceiveAsync(socket, token);
        Check(complete.GetProperty("method").GetString() == "$/stream/complete" &&
            Error(complete.GetProperty("params")) == -32001);
        // Disconnect with both kinds of peer-dependent operations outstanding.
        await SendAsync(other, """{"jsonrpc":"2.0","id":7,"method":"IJsonGateway.RangeAsync","params":[4]}""", token);
        Check((await ReceiveAsync(other, token)).GetProperty("result").TryGetProperty("streamId", out _));
        Check((await ReceiveAsync(other, token)).GetProperty("method").ValueEquals("$/stream/item"));
        await SendAsync(other, """{"jsonrpc":"2.0","id":8,"method":"IJsonGateway.CallbackAsync"}""", token);
        Check((await ReceiveAsync(other, token)).GetProperty("method").ValueEquals("Client.Apply"));
        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, token);
        await other.CloseAsync(WebSocketCloseStatus.NormalClosure, null, token);
        await app.StopAsync(token);

        async Task<HttpResponseMessage> PostAsync(string json)
        {
            using var body = new StringContent(json, Encoding.UTF8, "application/json");
            return await http.PostAsync("/rpc", body, token);
        }
    }

    [Test]
    public async Task PreparedProxyShouldPassBinaryArgumentsAndMetadataToTheUpstreamService()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var builder = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .ReplaceService<IJsonGateway>(new JsonGateway());
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = builder.Build();
        await using var client = SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", port).UseRequestTimeout().Build();
        await server.StartAsync(guard.Token);
        await client.ConnectAsync(guard.Token);
        var proxy = client.CreateProxy<IJsonGateway>();
        await proxy.PrepareAsync(TimeSpan.FromSeconds(5), guard.Token);
        await using var gateway = new JsonRpcBridgeDispatcher();
        gateway.RegisterProxy(proxy);
        var response = await CallAsync(gateway, """
            {"jsonrpc":"2.0","id":2,"method":"IJsonGateway.LabelAsync","params":["abc",7],"_meta":{"X-SharpLink-Meta-Tag":"gateway"}}
            """);
        Check(response.GetProperty("result").GetString() == "abc/7//gateway");
    }

    [Test]
    public async Task LocalNdjsonShouldHandleFinalUnterminatedLineAndSuppressNotificationOutput()
    {
        var service = new JsonGateway();
        await using var gateway = new JsonRpcBridgeDispatcher();
        gateway.RegisterService<IJsonGateway>(service);
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(Notify + "\n" + Add));
        using var output = new MemoryStream();
        await gateway.RunStdioAsync(input, output);
        Check(service.Observed == 35 && Parse(output.ToArray()).GetProperty("result").GetInt32() == 42);
    }

    [Test]
    public async Task HalfClosedInputMustUnblockCallbackAndCreditWithoutLosingFinalUnary()
    {
        await using var gateway = new JsonRpcBridgeDispatcher(new JsonRpcBridgeOptions { StreamWindow = 1 });
        gateway.RegisterService<IJsonGateway>(new JsonGateway());
        const string stream = """{"jsonrpc":"2.0","id":7,"method":"IJsonGateway.RangeAsync","params":[2]}""";
        const string callback = """{"jsonrpc":"2.0","id":8,"method":"IJsonGateway.CallbackAsync"}""";
        using var input = new MemoryStream(Encoding.UTF8.GetBytes($"{stream}\n{callback}\n{Add}"));
        using var output = new MemoryStream();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await gateway.RunStdioAsync(input, output, cancellationToken: guard.Token);
        var lines = Encoding.UTF8.GetString(output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => Parse(Encoding.UTF8.GetBytes(line))).ToArray();
        var end = lines.Single(line => line.TryGetProperty("method", out var name) && name.ValueEquals("$/stream/complete"));
        Check(end.GetProperty("params").GetProperty("count").GetInt32() == 1);
        Check(Error(end.GetProperty("params")) == -32001);
        var replies = lines.Where(line => line.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number)
            .ToDictionary(line => line.GetProperty("id").GetInt32());
        Check(Error(replies[8]) == -32001 && replies[1].GetProperty("result").GetInt32() == 42);
    }

    [Test]
    public async Task StalledOutputMustReleaseTheConnectionAndItsWriteGate()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var gateway = new JsonRpcBridgeDispatcher(new JsonRpcBridgeOptions
        {
            RequestTimeout = TimeSpan.FromMilliseconds(250)
        });
        gateway.RegisterService<IJsonGateway>(new JsonGateway());
        using var input = new MemoryStream(Encoding.UTF8.GetBytes($"{Add}\n{Add}"));
        using var output = new StalledOutput();
        await gateway.RunStdioAsync(input, output, cancellationToken: guard.Token);
        Check(!guard.IsCancellationRequested && output.Writes == 1);
        await CheckAdmissionReleasedAsync(gateway, guard.Token);
    }

    private sealed class StalledOutput : MemoryStream
    {
        internal int Writes;

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Writes);
            await Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, cancellationToken);
        }
    }

    [Test]
    public async Task BinaryUnaryHandlerCannotDropAOneWayInputStream()
    {
        await using var gateway = new JsonRpcBridgeDispatcher();
        var schema = new SharpLinkContractSchema("Events", "4", 22, [new("int", SchemaTypeKind.Int32)],
            [new("Publish", 23, 24, -1, -1, IsOneWay: true, Kind: SchemaMethodKind.OneWay,
                Streams: [new(0, "items", 0)])]);
        var handlers = new Dictionary<string, Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask<ReadOnlyMemory<byte>>>>
        {
            ["Publish"] = static (_, _) => ValueTask.FromResult(ReadOnlyMemory<byte>.Empty)
        };
        try { gateway.RegisterContract(schema, handlers); }
        catch (ArgumentException error) when (error.ParamName == "handlers") { return; }
        throw new InvalidOperationException("A unary binary handler accepted a streaming request.");
    }

    private static ClientWebSocket CreateSocket()
    {
        var socket = new ClientWebSocket();
        socket.Options.Proxy = null;
        socket.Options.SetRequestHeader("Authorization", "Bearer test");
        return socket;
    }

    private static async Task SendAsync(ClientWebSocket socket, string message, CancellationToken token)
    {
        var bytes = Encoding.UTF8.GetBytes(message);
        await socket.SendAsync(bytes.AsMemory(0, 3), WebSocketMessageType.Text, false, token);
        await socket.SendAsync(bytes.AsMemory(3), WebSocketMessageType.Text, true, token);
    }

    private static async Task<JsonElement> ReceiveAsync(ClientWebSocket socket, CancellationToken token)
    {
        var buffer = new byte[8192];
        var offset = 0;
        ValueWebSocketReceiveResult result;
        do
        {
            result = await socket.ReceiveAsync(buffer.AsMemory(offset), token);
            Check(result.MessageType == WebSocketMessageType.Text);
            offset += result.Count;
        } while (!result.EndOfMessage);
        return Parse(buffer.AsMemory(0, offset));
    }

    private static async Task<JsonElement> CallAsync(JsonRpcBridgeDispatcher gateway, string message)
        => Parse((await gateway.HandleMessageAsync(Encoding.UTF8.GetBytes(message)))!);

    private static JsonElement Parse(ReadOnlyMemory<byte> bytes)
    {
        using var document = JsonDocument.Parse(bytes);
        return document.RootElement.Clone();
    }

    private static int Error(JsonElement value) => value.GetProperty("error").GetProperty("code").GetInt32();

    private static void Check(bool succeeded, [CallerArgumentExpression(nameof(succeeded))] string? expression = null)
    {
        if (!succeeded) throw new InvalidOperationException(expression);
    }
}
