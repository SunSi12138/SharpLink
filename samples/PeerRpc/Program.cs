using System.Net;
using System.Security.Cryptography;
using PeerRpc;
using SharpLink.Abstractions;
using SharpLink.Client;
using SharpLink.Sdk;
using SharpLink.Server;

using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
var ct = timeout.Token;

// These independent credentials exist only for this in-process loopback demo.
var deviceKey = RandomNumberGenerator.GetBytes(32);
var hubKey = RandomNumberGenerator.GetBytes(32);
var ready = new TaskCompletionSource<IPeerSession>(TaskCreationOptions.RunContinuationsAsynchronously);
var hub = new Hub();
var listener = SharpLinkServerBuilder.Create()
    .UseTcp(0, IPAddress.Loopback)
    .AddService<IHub>(hub)
    .RequireAuthentication()
    .UseAuthenticator(Verify(deviceKey, "sensor-7", "report"))
    .UsePeerAuthenticator(Present(hubKey))
    .OnPeerConnected(peer =>
    {
        ready.TrySetResult(peer);
        return ValueTask.CompletedTask;
    });
var port = ((IPEndPoint)listener.Transport!.LocalEndPoint!).Port;
await using var server = listener.Build();
hub.Peers = server.Peers;
await server.StartAsync(ct);

await using var client = SharpLinkClientBuilder.Create()
    .UseTcp("127.0.0.1", port)
    .UseRequestTimeout(TimeSpan.FromSeconds(5))
    .UseAuthenticator(Present(deviceKey))
    .UsePeerAuthenticator(Verify(hubKey, "hub", "read"))
    .AddService<ISensor>(new Sensor())
    .Build();
await client.ConnectAsync(ct);

// Forward readiness can precede the authenticated reverse handshake.
var connected = await ready.Task.WaitAsync(ct);
if (!server.Peers.TryGetSession("sensor-7", out var selected) || selected != connected)
    throw new InvalidOperationException("Unexpected sensor session.");

var proxy = client.CreateProxy<IHub>(new RpcProxyOptions
{
    Metadata = new SharpLinkMetadata(new KeyValuePair<string, string>("batch", "morning"))
});
var report = await proxy.Service.ReportAsync(ct);
if (report != "sensor-7 morning 21,22,23")
    throw new InvalidOperationException($"Unexpected report: {report}");
Console.WriteLine(report);

await server.StopAsync(TimeSpan.FromSeconds(5), ct);
await client.StopAsync(ct);

static ISharpLinkClientAuthenticator Present(byte[] key)
    => SharpLinkAuthenticator.CreateClient(_ => ValueTask.FromResult<ReadOnlyMemory<byte>>(key));

static ISharpLinkServerAuthenticator Verify(byte[] key, string subject, string scope)
    => SharpLinkAuthenticator.CreateServer((request, _) => ValueTask.FromResult(
        CryptographicOperations.FixedTimeEquals(request.Payload.Span, key)
            ? SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext(subject, scopes: [scope]))
            : SharpLinkAuthenticationResult.Reject()));
