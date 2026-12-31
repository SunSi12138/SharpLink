using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using SharpLink.Interop.JsonRpc;
using SharpLink.Schema;

namespace SharpLink.IntegrationTests;

public sealed partial class JsonRpcGatewayTests
{
    private const string ListSchemas = """{"jsonrpc":"2.0","id":9,"method":"sharplink.schema.list"}""";

    [Test]
    public async Task NetworkDiscoveryRequiresIdentityAndHonorsBothPolicies()
    {
        await using var anonymous = new JsonRpcBridgeDispatcher(new JsonRpcBridgeOptions
        {
            EnableSchemaIntrospection = true,
            Authenticator = SharpLinkAuthenticator.CreateServer(static (_, _) =>
                ValueTask.FromResult(SharpLinkAuthenticationResult.Success))
        });
        anonymous.RegisterService<IJsonGateway>(new JsonGateway());
        Check(Error(await PostLoopbackAsync(anonymous, Schema)) == -32005);
        Check(Error(await PostLoopbackAsync(anonymous, ListSchemas)) == -32005);
        Check((await PostLoopbackAsync(anonymous, Add)).GetProperty("result").GetInt32() == 42);

        await using var gateway = new JsonRpcBridgeDispatcher(new JsonRpcBridgeOptions
        {
            EnableSchemaIntrospection = true,
            EnableDetailedErrors = true,
            Authenticator = SharpLinkAuthenticator.CreateServer(static (_, _) => ValueTask.FromResult(
                SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext("reader")))),
            Authorize = static (identity, method) => identity?.Subject == "reader" && (method switch
            {
                "sharplink.schema.list" => false,
                "IJsonGateway.AddAsync" => throw new InvalidOperationException("sensitive policy"),
                _ => true
            }),
            CanDiscover = static (_, _) => throw new InvalidOperationException("sensitive contract")
        });
        gateway.RegisterService<IJsonGateway>(new JsonGateway());
        foreach (var request in new[] { Schema, ListSchemas, Add })
        {
            var response = await PostLoopbackAsync(gateway, request);
            Check(Error(response) == -32007 && !response.GetRawText().Contains("sensitive", StringComparison.Ordinal));
        }
    }

    [Test]
    public async Task DiscoveryBindsTheDeclaredArgumentShape()
    {
        await using var gateway = new JsonRpcBridgeDispatcher(new JsonRpcBridgeOptions { EnableSchemaIntrospection = true });
        gateway.RegisterService<IJsonGateway>(new JsonGateway());
        var positional = await CallAsync(gateway, """
            {"jsonrpc":"2.0","id":2,"method":"sharplink.schema.get","params":["IJsonGateway"]}
            """);
        Check(positional.GetProperty("result").GetRawText() == (await CallAsync(gateway, Schema))
            .GetProperty("result").GetRawText());
        Check(Error(await CallAsync(gateway, """
            {"jsonrpc":"2.0","id":1,"method":"sharplink.schema.get","params":{"contract":"a","contract":"IJsonGateway"}}
            """)) == -32602);
        Check(Error(await CallAsync(gateway, """
            {"jsonrpc":"2.0","id":3,"method":"sharplink.schema.list","params":["extra"]}
            """)) == -32602);
        await CheckEnumSchemaNegotiationAsync();
    }

    private static async Task CheckEnumSchemaNegotiationAsync()
    {
        var manifest = SharpLinkGeneratedAssemblyCatalog.CreateSnapshot().OfType<ISharpLinkGeneratedSchemaManifest>()
            .Single(item => item.OwnerAssembly == typeof(ICliCalculator).Assembly);
        var original = Encoding.UTF8.GetString(manifest.GetSchema(typeof(ICliCalculator)));
        var enhanced = Encoding.UTF8.GetString(manifest.GetSchemaWithEnumMembers(typeof(ICliCalculator)));
        Check(original != enhanced && !original.Contains("\"enums\":", StringComparison.Ordinal));
        var schema = SharpLinkSchemaCodec.Decode(Encoding.UTF8.GetBytes(enhanced));
        Check(schema.Enums!.Single().Members.Any(member => member.Value == "18446744073709551615"));

        var options = new JsonRpcBridgeOptions
        {
            EnableSchemaIntrospection = true,
            Authenticator = SharpLinkAuthenticator.CreateServer(static (_, _) => ValueTask.FromResult(
                SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext("reader")))),
            Authorize = static (identity, method) => identity?.Subject == "reader" && method == "sharplink.schema.get",
            CanDiscover = static (_, name) => name == nameof(ICliCalculator)
        };
        await using var local = new JsonRpcBridgeDispatcher(options);
        local.RegisterService<ICliCalculator>(new CliCalculator());
        await CheckRepresentationsAsync(local);

        const string enhancedRequest = """
            {"jsonrpc":"2.0","id":8,"method":"sharplink.schema.get","params":["ICliCalculator",true]}
            """;
        var overhead = """{"jsonrpc":"2.0","id":8,"result":}"""u8.Length;
        await CheckBudgetAsync(Encoding.UTF8.GetByteCount(enhanced) + overhead, enhanced);
        await CheckBudgetAsync(Encoding.UTF8.GetByteCount(enhanced) + overhead - 1, original);
        await CheckBudgetAsync(Encoding.UTF8.GetByteCount(original) + overhead, original);
        await CheckBudgetAsync(Encoding.UTF8.GetByteCount(original) + overhead - 1, null);

        async Task CheckBudgetAsync(int limit, string? expected)
        {
            await using var bounded = new JsonRpcBridgeDispatcher(new JsonRpcBridgeOptions
            {
                EnableSchemaIntrospection = true,
                MaxJsonPayloadBytes = limit
            });
            bounded.RegisterService<ICliCalculator>(new CliCalculator());
            var response = await CallAsync(bounded, enhancedRequest);
            if (expected is null) Check(Error(response) == -32004);
            else Check(response.GetProperty("result").GetRawText() == expected);
        }

        await using var handlers = new JsonRpcBridgeDispatcher(options);
        handlers.RegisterContract(schema, new Dictionary<string,
            Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask<ReadOnlyMemory<byte>>>>());
        await CheckRepresentationsAsync(handlers);

        var builder = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .AddService<ICliCalculator>(new CliCalculator());
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var server = builder.Build();
        await server.StartAsync(guard.Token);
        await using var client = SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", port).UseRequestTimeout().Build();
        await client.ConnectAsync(guard.Token);
        var proxy = client.CreateProxy<ICliCalculator>();
        await proxy.PrepareAsync(TimeSpan.FromSeconds(5), guard.Token);
        await using var forwarding = new JsonRpcBridgeDispatcher(options);
        forwarding.RegisterProxy(proxy);
        await CheckRepresentationsAsync(forwarding);

        async Task CheckRepresentationsAsync(JsonRpcBridgeDispatcher gateway)
        {
            const string batch = """
                [
                  {"jsonrpc":"2.0","id":1,"method":"sharplink.schema.get","params":{"contract":"ICliCalculator"}},
                  {"jsonrpc":"2.0","id":2,"method":"sharplink.schema.get","params":{"contract":"ICliCalculator","includeEnumMembers":true}},
                  {"jsonrpc":"2.0","id":3,"method":"sharplink.schema.get","params":["ICliCalculator",false]},
                  {"jsonrpc":"2.0","id":4,"method":"sharplink.schema.get","params":["ICliCalculator",true]},
                  {"jsonrpc":"2.0","id":5,"method":"sharplink.schema.get","params":["ICliCalculator","true"]},
                  {"jsonrpc":"2.0","id":6,"method":"sharplink.schema.get","params":{"contract":"ICliCalculator","includeEnumMembers":true,"includeEnumMembers":false}},
                  {"jsonrpc":"2.0","id":7,"method":"sharplink.schema.get","params":["ICliCalculator"]}
                ]
                """;
            var replies = (await PostLoopbackAsync(gateway, batch)).EnumerateArray()
                .ToDictionary(reply => reply.GetProperty("id").GetInt32());
            Check(replies.Count == 7);
            foreach (var id in new[] { 1, 3, 7 }) Check(replies[id].GetProperty("result").GetRawText() == original);
            foreach (var id in new[] { 2, 4 }) Check(replies[id].GetProperty("result").GetRawText() == enhanced);
            Check(Error(replies[5]) == -32602 && Error(replies[6]) == -32602);
        }
    }

    [Test]
    public async Task MetadataIsBoundedAcrossHeadersAndEnvelopeAndCannotReplaceIdentity()
    {
        await using var gateway = new JsonRpcBridgeDispatcher(new JsonRpcBridgeOptions
        {
            MaxMetadataBytes = 20,
            Authenticator = SharpLinkAuthenticator.CreateServer(static (_, _) => ValueTask.FromResult(
                SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext("alice"))))
        });
        gateway.RegisterService<IJsonGateway>(new JsonGateway());

        static void AddHeader(HttpRequest request) => request.Headers["X-SharpLink-Meta-Tag"] = "trace";
        var ignored = Label.Insert(1, "\"_meta\":{\"subject\":\"bob\",\"Authorization\":\"alice\"},");
        var label = await PostLoopbackAsync(gateway, ignored, AddHeader);
        Check(label.TryGetProperty("result", out var result) && result.GetString() == "abc/7/alice/trace", label.GetRawText());
        var duplicate = Label.Insert(1, "\"_meta\":{\"x-sharplink-meta-TAG\":\"x\"},");
        Check(Error(await PostLoopbackAsync(gateway, duplicate, AddHeader)) == -32602);
        var overflow = Label.Insert(1, "\"_meta\":{\"X-SharpLink-Meta-id\":\"1\"},");
        Check(Error(await PostLoopbackAsync(gateway, overflow, AddHeader)) == -32004);
        Check(Error(await PostLoopbackAsync(gateway, Label, static request =>
            request.Headers["X-SharpLink-Meta-Tag"] = new[] { "one", "two" }, 400)) == -32602);
        var wait = Wait.Insert(1, "\"_meta\":{\"timeoutMs\":10000},");
        Check(Error(await PostLoopbackAsync(gateway, wait, static request =>
            request.Headers["X-SharpLink-Timeout-Ms"] = "50")) == -32002);
    }

    [Test]
    public async Task BatchAndDepthChecksPrecedeExecutionAndAdmissionChargesEachItem()
    {
        await using var gateway = new JsonRpcBridgeDispatcher(new JsonRpcBridgeOptions
        {
            EnableSchemaIntrospection = true,
            MaxBatchSize = 2,
            MaxJsonDepth = 3,
            ConfigureAdmission = static options => options.Global.UseFixedWindow(static window =>
            {
                window.PermitLimit = 1;
                window.Window = TimeSpan.FromMinutes(1);
            })
        });
        var service = new JsonGateway();
        gateway.RegisterService<IJsonGateway>(service);
        Check(Error(await CallAsync(gateway, $"[{Notify},{Add},{ListSchemas}]")) == -32004);
        Check(Error(await CallAsync(gateway, """
            {"jsonrpc":"2.0","id":1,"method":"IJsonGateway.AddAsync","params":[[[1]]]}
            """)) == -32700);
        Check(service.Observed == 0 && service.AddCalls == 0);
        var replies = await CallAsync(gateway, $"[{Notify},{Add}]");
        Check(replies.GetArrayLength() == 1 && service.Observed == 35 && service.AddCalls == 0);
        CheckRateRejection(replies[0]);
        CheckRateRejection(await CallAsync(gateway, ListSchemas));

        static void CheckRateRejection(JsonElement response)
        {
            Check(Error(response) == -32004);
            var data = response.GetProperty("error").GetProperty("data");
            Check(data.GetProperty("code").ValueEquals("ResourceExhausted"));
            Check(data.GetProperty("detailCode").GetUInt16() == SharpLinkErrorDetails.ResourceExhausted.AdmissionRate);
        }
    }

    private static async Task<JsonElement> PostLoopbackAsync(JsonRpcBridgeDispatcher gateway, string body,
        Action<HttpRequest>? configure = null, int status = StatusCodes.Status200OK)
    {
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(body));
        using var output = new MemoryStream();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var http = new DefaultHttpContext { RequestAborted = guard.Token };
        http.Connection.LocalIpAddress = IPAddress.Loopback;
        http.Connection.RemoteIpAddress = IPAddress.Loopback;
        http.Request.Method = "POST";
        http.Request.Body = input;
        http.Response.Body = output;
        configure?.Invoke(http.Request);
        await gateway.HandleHttpAsync(http);
        Check(http.Response.StatusCode == status);
        return Parse(output.ToArray());
    }

    private static async Task CheckPeerErrorMappingAsync(ClientWebSocket socket, CancellationToken token)
    {
        // Exercise every concrete code through an actual reverse request and the outer error response.
        var codes = new Dictionary<SharpLinkErrorCode, int>
        {
            [SharpLinkErrorCode.RemoteError] = -32603,
            [SharpLinkErrorCode.AuthenticationRejected] = -32005,
            [SharpLinkErrorCode.AuthenticationExpired] = -32006,
            [SharpLinkErrorCode.AuthorizationDenied] = -32007,
            [SharpLinkErrorCode.ConnectionClosed] = -32603,
            [SharpLinkErrorCode.HeartbeatTimeout] = -32603,
            [SharpLinkErrorCode.ProtocolViolation] = -32600,
            [SharpLinkErrorCode.DataLoss] = -32603,
            [SharpLinkErrorCode.ResourceExhausted] = -32004,
            [SharpLinkErrorCode.Unavailable] = -32003,
            [SharpLinkErrorCode.Cancelled] = -32001,
            [SharpLinkErrorCode.InvalidArgument] = -32602,
            [SharpLinkErrorCode.DeadlineExceeded] = -32002,
            [SharpLinkErrorCode.NotFound] = -32601,
            [SharpLinkErrorCode.AlreadyExists] = -32603,
            [SharpLinkErrorCode.PermissionDenied] = -32007,
            [SharpLinkErrorCode.FailedPrecondition] = -32603,
            [SharpLinkErrorCode.Aborted] = -32003,
            [SharpLinkErrorCode.OutOfRange] = -32602,
            [SharpLinkErrorCode.Unimplemented] = -32601,
            [SharpLinkErrorCode.Internal] = -32603,
            [SharpLinkErrorCode.RouteRetired] = -32003,
            [SharpLinkErrorCode.NotPrepared] = -32003
        };
        Check(codes.Count + 1 == Enum.GetValues<SharpLinkErrorCode>().Length);
        foreach (var (code, number) in codes)
        {
            await SendAsync(socket, """{"jsonrpc":"2.0","id":3,"method":"IJsonGateway.CallbackAsync"}""", token);
            var callbackId = (await ReceiveAsync(socket, token)).GetProperty("id").GetString();
            await SendAsync(socket, $$$"""
                {"jsonrpc":"2.0","id":"{{{callbackId}}}","error":{
                  "code":{{{number}}},"message":"private reason","data":{"code":"{{{code}}}","detailCode":57345}
                }}
                """, token);
            var response = await ReceiveAsync(socket, token);
            Check(response.GetProperty("id").GetInt32() == 3 && Error(response) == number);
            var error = response.GetProperty("error");
            Check(!error.GetRawText().Contains("private reason", StringComparison.Ordinal));
            var data = error.GetProperty("data");
            Check(data.GetProperty("code").GetString() == code.ToString());
            Check(data.GetProperty("detailCode").GetUInt16() == 57345);
        }
    }

    private static async Task CheckCreditOverflowAsync(ClientWebSocket socket, CancellationToken token)
    {
        await SendAsync(socket, """{"jsonrpc":"2.0","id":6,"method":"IJsonGateway.RangeAsync","params":[3]}""", token);
        var ack = await ReceiveAsync(socket, token);
        var id = ack.GetProperty("result").GetProperty("streamId").GetString();
        Check((await ReceiveAsync(socket, token)).GetProperty("params").GetProperty("seq").GetInt32() == 0);
        await SendAsync(socket, $$$"""
            {"jsonrpc":"2.0","method":"$/stream/credit","params":{"streamId":"{{{id}}}","credit":2}}
            """, token);
        var terminal = await ReceiveAsync(socket, token);
        Check(terminal.GetProperty("method").ValueEquals("$/stream/complete"));
        var data = terminal.GetProperty("params");
        Check(data.GetProperty("streamId").GetString() == id && data.GetProperty("count").GetInt32() == 1);
        Check(Error(data) == -32001);
    }

    private static async Task CheckCallbackIdsAcrossSessionsAsync(
        ClientWebSocket first, ClientWebSocket second, CancellationToken token)
    {
        // Both clients reuse the same request ID and each has one pending callback slot.
        var firstId = await StartCallbackAsync(first);
        var secondId = await StartCallbackAsync(second);
        Check(firstId == "s:1" && secondId == "s:2");

        await ReplyAsync(second, secondId, "17", token);
        Check((await ReceiveAsync(second, token)).GetProperty("result").GetInt32() == 17);
        await ReplyAsync(first, firstId, "42", token);
        Check((await ReceiveAsync(first, token)).GetProperty("result").GetInt32() == 42);

        async Task<string> StartCallbackAsync(ClientWebSocket socket)
        {
            await SendAsync(socket, """{"jsonrpc":"2.0","id":3,"method":"IJsonGateway.CallbackAsync"}""", token);
            var callback = await ReceiveAsync(socket, token);
            Check(callback.GetProperty("method").ValueEquals("Client.Apply"));
            return CallbackId(callback);
        }
    }

    private static async Task CheckPendingCallbackLimitAsync(ClientWebSocket socket, CancellationToken token)
    {
        const string callback = """{"jsonrpc":"2.0","id":11,"method":"IJsonGateway.CallbackAsync"}""";
        await SendAsync(socket, callback, token);
        var first = (await ReceiveAsync(socket, token)).GetProperty("id").GetString();
        await SendAsync(socket, """{"jsonrpc":"2.0","id":12,"method":"IJsonGateway.CallbackAsync"}""", token);
        var rejected = await ReceiveAsync(socket, token);
        Check(rejected.GetProperty("id").GetInt32() == 12 && Error(rejected) == -32004);

        await SendAsync(socket, $$$"""
            {"jsonrpc":"2.0","id":"{{{first}}}","error":{"code":-32007,"message":"peer",
              "data":{"code":"AuthorizationDenied","code":"PermissionDenied"}
            }}
            """, token);
        var ambiguous = await ReceiveAsync(socket, token);
        Check(ambiguous.GetProperty("id").GetInt32() == 11 && Error(ambiguous) == -32600);

        // A late result in the old callback domain must never complete the new request.
        await SendAsync(socket, callback, token);
        var second = (await ReceiveAsync(socket, token)).GetProperty("id").GetString();
        Check(second != first);
        await SendAsync(socket, $$"""{"jsonrpc":"2.0","id":"{{first}}","result":42}""", token);
        await SendAsync(socket, $$$"""
            {"jsonrpc":"2.0","id":"{{{second}}}","error":{"code":-32004,"message":"peer",
              "data":{"code":"PermissionDenied","detailCode":65536}
            }}
            """, token);
        var failure = await ReceiveAsync(socket, token);
        var data = failure.GetProperty("error").GetProperty("data");
        Check(Error(failure) == -32004 && data.GetProperty("code").ValueEquals("ResourceExhausted"));
        Check(data.GetProperty("detailCode").GetUInt16() == 0);
    }
}
