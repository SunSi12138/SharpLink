using System.Security.Authentication;
using SharpLink.Testing;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    public async Task MutualTlsIsCompleteBeforePublishingEitherPeer()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 20348)) return;
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        using var certificates = new Tls13TestCertificates();
        await using var server = SharpLinkNode.CreateBuilder()
            .ListenTcp("tls", IPAddress.Loopback, 0, certificates.ServerOptions(mutual: true)).AllowAnonymous("tls").Build();
        await using var service = await server.CreateServiceAsync<INodeV5Counter>(new Counter(2), Expose.On("tls"), ct);
        await server.StartAsync(ct);
        var port = ((IPEndPoint)server.GetLocalEndPoint("tls")!).Port;
        var wrongHost = certificates.ClientOptions(certificates.Client);
        wrongHost.TargetHost = "wrong.example";
        await using var client = SharpLinkNode.CreateBuilder()
            .DialTcp("invalid", "127.0.0.1", port, wrongHost)
            .DialTcp("missing", "127.0.0.1", port, certificates.ClientOptions(null))
            .DialTcp("valid", "127.0.0.1", port, certificates.ClientOptions(certificates.Client))
            .AllowAnonymous("invalid", "missing", "valid").Build();
        await client.StartAsync(ct);
        foreach (var rejected in new[] { "invalid", "missing" })
        {
            await ExpectAsync<Exception>(() => client.ConnectAsync(rejected, ct),
                e => e is AuthenticationException or IOException or SocketException or SharpLinkException);
            Check(server.Peers.Sessions.Count == 0 && client.Peers.Sessions.Count == 0, "Unverified TLS session published.");
        }
        var peer = await client.ConnectAsync("valid", ct);
        Check(await peer.GetProxy<INodeV5Counter>().Add(40, ct) == 42, "Mutual TLS failed after a rejected handshake.");
    }
}
