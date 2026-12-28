using System.Net;
using System.Security.Cryptography;
using System.Text;
using JsonRpc.Gateway;
using SharpLink.Abstractions;
using SharpLink.Interop.JsonRpc;
using SharpLink.Server;

var token = Environment.GetEnvironmentVariable("SHARPLINK_SAMPLE_TOKEN");
if (string.IsNullOrWhiteSpace(token))
    throw new InvalidOperationException("Set SHARPLINK_SAMPLE_TOKEN before starting the gateway.");
var expected = Encoding.UTF8.GetBytes($"Bearer {token}");
var port = int.Parse(Environment.GetEnvironmentVariable("SHARPLINK_SAMPLE_PORT") ?? "5088",
    System.Globalization.CultureInfo.InvariantCulture);

var builder = WebApplication.CreateSlimBuilder(args);
builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, port));
await using var bridge = new JsonRpcBridgeDispatcher(new JsonRpcBridgeOptions
{
    ExtractCredentials = static context => Encoding.UTF8.GetBytes(context.Request.Headers.Authorization.ToString()),
    Authenticator = SharpLinkAuthenticator.CreateServer((request, _) => ValueTask.FromResult(
        CryptographicOperations.FixedTimeEquals(request.Payload.Span, expected)
            ? SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext(subject: "sample"))
            : SharpLinkAuthenticationResult.Reject())),
    EnableSchemaIntrospection = true,
    CanDiscover = static (identity, name) => identity?.Subject == "sample" && name == nameof(IQuotes),
    ConfigureAdmission = static policy => policy.Global.UseConcurrency(2),
    StreamWindow = 1,
    MaxBatchSize = 4,
    RequestTimeout = TimeSpan.FromSeconds(20)
});
bridge.RegisterService<IQuotes>(new Quotes());

await using var app = builder.Build();
app.UseWebSockets();
app.MapSharpLinkJsonRpc(bridge);
await app.StartAsync();
Console.WriteLine($"JSONRPC_READY {app.Urls.Single()}");
await app.WaitForShutdownAsync();
