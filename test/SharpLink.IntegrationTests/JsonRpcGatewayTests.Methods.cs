using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using SharpLink.DynamicClient;
using SharpLink.Interop.JsonRpc;
using SharpLink.Schema;

namespace SharpLink.IntegrationTests;

public sealed partial class JsonRpcGatewayTests
{
    private const string MethodsQuery = """
        {"jsonrpc":"2.0","id":7,"method":"sharplink.schema.methods","params":{"contract":"IJsonGateway"}}
        """;

    [Test]
    public async Task MethodDiscoveryRequiresIdentityAndFiltersBoundHandlersWithoutChangingLegacySchema()
    {
        await using var anonymous = new JsonRpcBridgeDispatcher(new JsonRpcBridgeOptions { EnableSchemaIntrospection = true });
        Check(Error(await PostLoopbackAsync(anonymous, MethodsQuery)) == -32005);

        var visible = true;
        var grant = true;
        await using var gateway = new JsonRpcBridgeDispatcher(new JsonRpcBridgeOptions
        {
            EnableSchemaIntrospection = true,
            Authenticator = SharpLinkAuthenticator.CreateServer(static (_, _) => ValueTask.FromResult(
                SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext("reader")))),
            CanDiscover = (identity, _) => visible && identity?.Subject == "reader",
            Authorize = (identity, method) => identity?.Subject == "reader" && (method switch
            {
                "sharplink.schema.methods" => grant,
                "IJsonGateway.NotifyAsync" => false,
                _ => true
            })
        });
        var schema = SharpLinkSchemaCodec.Decode(SharpLinkGeneratedSchemas.Get<IJsonGateway>());
        gateway.RegisterContract(schema, new Dictionary<string,
            Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask<ReadOnlyMemory<byte>>>>
        {
            ["AddAsync"] = static (_, _) => ValueTask.FromResult<ReadOnlyMemory<byte>>(new byte[] { 42, 0, 0, 0 }),
            ["NotifyAsync"] = static (_, _) => ValueTask.FromResult(ReadOnlyMemory<byte>.Empty)
        });

        var legacy = (await PostLoopbackAsync(gateway, Schema)).GetProperty("result");
        Check(SharpLinkSchemaCodec.Decode(Encoding.UTF8.GetBytes(legacy.GetRawText())).Methods.Count == schema.Methods.Count);
        var published = (await PostLoopbackAsync(gateway, MethodsQuery)).GetProperty("result");
        Check(published.GetArrayLength() == 1 && published[0].ValueEquals("IJsonGateway.AddAsync"));
        Check((await PostLoopbackAsync(gateway, Add)).GetProperty("result").GetInt32() == 42);
        Check(Error(await PostLoopbackAsync(gateway, """
            {"jsonrpc":"2.0","id":7,"method":"sharplink.schema.methods","params":["IJsonGateway",false]}
            """)) == -32602);
        visible = false;
        Check(Error(await PostLoopbackAsync(gateway, MethodsQuery)) == -32601);
        visible = true;
        grant = false;
        Check(Error(await PostLoopbackAsync(gateway, MethodsQuery)) == -32007);
    }

    [Test]
    public async Task NetworkDiscoveryFiltersMountedNativeRoutesByTransportAndIdentity()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = guard.Token;
        var builder = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .DisableAutomaticServiceRegistration().ReplaceService<IJsonGateway>(new JsonGateway())
            .RequireAuthentication().UseAuthenticator(SharpLinkAuthenticator.CreateServer(
                static (request, _) => ValueTask.FromResult(request.Payload.Span.SequenceEqual("reader"u8)
                    ? SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext("reader"))
                    : SharpLinkAuthenticationResult.Reject())))
            .EnableSchemaIntrospection(options =>
            {
                options.Allow<IJsonGateway>();
                options.Authorize = static identity => identity.Subject == "reader";
            });
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = builder.Build();
        await server.StartAsync(ct);
        await using var client = SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", port).UseRequestTimeout()
            .UseAuthenticator(SharpLinkAuthenticator.CreateClient(
                static _ => ValueTask.FromResult<ReadOnlyMemory<byte>>("reader"u8.ToArray())))
            .BuildSchemaOnlyClient();
        await client.ConnectAsync(ct);

        const string contract = "SharpLink.IntegrationTests.IJsonGateway";
        const string query = """
            {"jsonrpc":"2.0","id":3,"method":"sharplink.schema.methods","params":["SharpLink.IntegrationTests.IJsonGateway"]}
            """;
        await using var gateway = new JsonRpcBridgeDispatcher(new JsonRpcBridgeOptions
        {
            EnableSchemaIntrospection = true,
            ExtractCredentials = static ctx => Encoding.UTF8.GetBytes(ctx.Request.Headers.Authorization.ToString()),
            Authenticator = SharpLinkAuthenticator.CreateServer(static (request, _) => ValueTask.FromResult(
                request.Payload.Span.SequenceEqual("Bearer test"u8)
                    ? SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext("viewer"))
                    : SharpLinkAuthenticationResult.Reject())),
            CanDiscover = static (identity, name) => identity?.Subject == "viewer" && name == contract,
            Authorize = static (identity, method) => identity?.Subject == "viewer" &&
                (method is "sharplink.schema.methods" or "sharplink.capabilities" || method == contract + ".AddAsync" ||
                 method == contract + ".RangeAsync")
        });
        await gateway.MountSchemasAsync(client, [contract], ct);
        await using var app = WebApplication.CreateSlimBuilder().Build();
        app.Urls.Add("http://127.0.0.1:0");
        app.UseWebSockets();
        app.MapSharpLinkJsonRpc(gateway);
        await app.StartAsync(ct);
        var address = new Uri(app.Urls.Single());
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = address };
        http.DefaultRequestHeaders.Add("Authorization", "Bearer test");
        using var body = new StringContent(query, Encoding.UTF8, "application/json");
        using var response = await http.PostAsync("/rpc", body, ct);
        var unary = Parse(await response.Content.ReadAsByteArrayAsync(ct)).GetProperty("result");
        Check(unary.GetArrayLength() == 1 && unary[0].ValueEquals(contract + ".AddAsync"));

        using var socket = CreateSocket();
        await socket.ConnectAsync(new UriBuilder(address) { Scheme = "ws", Path = "/rpc/ws" }.Uri, ct);
        await SendAsync(socket, query, ct);
        var before = (await ReceiveAsync(socket, ct)).GetProperty("result");
        Check(before.GetArrayLength() == 1 && before[0].ValueEquals(contract + ".AddAsync"));
        await NegotiateOutputAsync(socket, ct);
        await SendAsync(socket, query, ct);
        var methods = (await ReceiveAsync(socket, ct)).GetProperty("result");
        Check(methods.GetArrayLength() == 2 && methods[0].ValueEquals(contract + ".AddAsync") &&
            methods[1].ValueEquals(contract + ".RangeAsync"));
        await SendAsync(socket, Add.Replace("IJsonGateway", contract, StringComparison.Ordinal), ct);
        Check((await ReceiveAsync(socket, ct)).GetProperty("result").GetInt32() == 42);
        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, string.Empty, ct);
    }
}
