using System.Net;
using System.Security.Cryptography;
using System.Text;
using JsonRpc.Gateway;
using SharpLink.Abstractions;
using SharpLink.Interop.JsonRpc;
using SharpLink;
using SharpLink.Server;

var token = Environment.GetEnvironmentVariable("SHARPLINK_SAMPLE_TOKEN");
if (string.IsNullOrWhiteSpace(token))
    throw new InvalidOperationException("Set SHARPLINK_SAMPLE_TOKEN before starting the gateway.");
var expected = Encoding.UTF8.GetBytes($"Bearer {token}");
var stdio = args is ["--stdio"] or ["--stdio-content-length"];
var options = new JsonRpcBridgeOptions
{
    StdioFraming = args is ["--stdio-content-length"]
        ? JsonRpcStdioFraming.ContentLength : JsonRpcStdioFraming.Ndjson,
    ExtractCredentials = static context => Encoding.UTF8.GetBytes(context.Request.Headers.Authorization.ToString()),
    Authenticator = SharpLinkAuthenticator.CreateServer((request, _) => ValueTask.FromResult(
        CryptographicOperations.FixedTimeEquals(request.Payload.Span, expected)
            ? SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext(subject: "sample"))
            : SharpLinkAuthenticationResult.Reject())),
    EnableSchemaIntrospection = true,
    CanDiscover = static (identity, name) => identity?.Subject == "sample" && name == nameof(IQuotes),
    ConfigureAdmission = static policy => policy.Global.UseConcurrency(2),
    // Queue a third item in a mixed batch before it reaches the two-call admission limit.
    MaxConcurrentRequests = 2,
    StreamWindow = 1,
    MaxBatchSize = 4,
    RequestTimeout = TimeSpan.FromSeconds(20)
};
if (args is ["--mount"])
{
    await MountedGateway.RunAsync(options, SamplePort());
    return;
}

await using var bridge = new JsonRpcBridgeDispatcher(options);
bridge.RegisterPeerContract<IQuoteClient>(static identity => identity.Subject == "sample", "Client");
await using var node = SharpLinkNode.CreateBuilder().Gateway("json").AllowAnonymous("json").AllowDiscovery("json").Build();
await using var quotes = await node.CreateServiceAsync<IQuotes>(new Quotes { Peers = bridge.Peers }, Expose.On("json"));
await using var math = await node.CreateServiceAsync<IMath>(new StreamingMath { Peers = bridge.Peers }, Expose.On("json"));
await node.StartAsync();
bridge.RegisterService(quotes, "json");
bridge.RegisterService(math, "json");
bridge.RegisterPeerContract<IMath>(static identity => identity.Subject == "sample", "PeerMath");

if (stdio)
{
    var credential = Environment.GetEnvironmentVariable("SHARPLINK_STDIO_TOKEN");
    await bridge.RunStdioAsync(Console.OpenStandardInput(), Console.OpenStandardOutput(),
        Encoding.UTF8.GetBytes($"Bearer {credential}"));
    return;
}

static int SamplePort() => int.Parse(Environment.GetEnvironmentVariable("SHARPLINK_SAMPLE_PORT") ?? "5088",
    System.Globalization.CultureInfo.InvariantCulture);

var port = SamplePort();
var builder = WebApplication.CreateSlimBuilder(args);
builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, port));
await using var app = builder.Build();
app.UseWebSockets();
app.MapSharpLinkJsonRpc(bridge);
app.Map("/rpc/peer", (RequestDelegate)AskForDiscountAsync);
await app.StartAsync();
Console.WriteLine($"JSONRPC_READY {app.Urls.Single()}");
await app.WaitForShutdownAsync();

// Give each demonstration socket its own registry so simultaneous sample clients
// with the same credential can never receive one another's requests.
async Task AskForDiscountAsync(HttpContext context)
{
    await using var sender = new JsonRpcBridgeDispatcher(new JsonRpcBridgeOptions
    {
        Authenticator = options.Authenticator,
        ExtractCredentials = options.ExtractCredentials,
        RequestTimeout = options.RequestTimeout
    });
    sender.RegisterPeerContract<IQuoteClient>(static identity => identity.Subject == "sample", "Client");
    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
    timeout.CancelAfter(options.RequestTimeout);
    var connection = sender.HandleWebSocketAsync(context);
    try
    {
        while (!connection.IsCompleted)
        {
            if (sender.Peers.TryGetSession("sample", out var session) && session is not null)
            {
                var client = session.GetProxy<IQuoteClient>();
                var discounted = await client.Discount(750, timeout.Token);
                await client.Accepted(discounted);
                await connection.WaitAsync(timeout.Token);
                break;
            }
            await Task.Delay(10, timeout.Token);
        }
    }
    finally
    {
        if (!connection.IsCompleted) context.Abort();
        await connection;
    }
}
