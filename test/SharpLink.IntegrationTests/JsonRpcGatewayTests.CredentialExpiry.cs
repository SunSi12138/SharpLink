using System.Text;
using SharpLink.Interop.JsonRpc;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed partial class JsonRpcGatewayTests
{
    [Test]
    public async Task V5GatewayCredentialExpiryRejectsTheNextLocalCall()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        // Keep the JSON session valid on system time. Only the node's admission clock advances.
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var lifetime = TimeSpan.FromHours(1);
        var identity = new SharpLinkAuthenticationContext("user", scopes: ["add"], expiresAt: clock.GetUtcNow() + lifetime);
        await using var node = SharpLinkNode.CreateBuilder().Gateway("json").AllowAnonymous("json")
            .ConfigureRuntime(runtime => runtime.UseTimeProvider(clock)).Build();
        var instance = new JsonGateway();
        await using var service = await node.CreateServiceAsync<IJsonGateway>(instance, Expose.On("json").RequireScope("add"), ct);
        await node.StartAsync(ct);
        await using var gateway = new JsonRpcBridgeDispatcher();
        gateway.RegisterService(service, "json");
        var session = new JsonRpcBridgeDispatcher.Session(gateway, gateway.LocalSessionId, identity);
        var request = Encoding.UTF8.GetBytes(Add);
        var first = Parse((await session.DispatchAsync(request, ct))!);
        Check(first.GetProperty("result").GetInt32() == 42 && instance.AddCalls == 1);

        clock.Advance(lifetime);
        var denied = Parse((await session.DispatchAsync(request, ct))!);
        Check(denied.GetProperty("id").GetInt32() == 1 && Error(denied) == -32007);
        Check(denied.GetProperty("error").GetProperty("data").GetProperty("code").ValueEquals("AuthorizationDenied"));
        Check(instance.AddCalls == 1 && node.AdmissionSnapshot == default);
    }

    [Test]
    public async Task V5GatewayCredentialExpiryRejectsTheNextForwardedCallBeforeDisconnect()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var clock = new ManualTimeProvider();
        var lifetime = TimeSpan.FromMilliseconds(100);
        var identity = new SharpLinkAuthenticationContext("gateway", scopes: ["add"], expiresAt: clock.GetUtcNow() + lifetime);
        var verifier = SharpLinkAuthenticator.CreateServer((_, _) => ValueTask.FromResult(
            SharpLinkAuthenticationResult.Authenticate(identity)));
        var credentials = SharpLinkAuthenticator.CreateClient(_ => ValueTask.FromResult<ReadOnlyMemory<byte>>(new byte[] { 1 }));
        var pipe = "n5-gateway-expiry-" + Guid.NewGuid().ToString("N");
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).Authenticate("api", verifier)
            .AllowDiscovery("api").ConfigureRuntime(runtime => runtime.UseTimeProvider(clock)).Build();
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("upstream", pipe).UseCredentials("upstream", credentials)
            .UseGeneratedManifests([]).Build();
        var instance = new JsonGateway();
        await using var service = await server.CreateServiceAsync<IJsonGateway>(instance, Expose.On("api").RequireScope("add"), ct);
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        await using var session = await client.OpenSessionAsync("upstream", ct);
        await using var gateway = new JsonRpcBridgeDispatcher();
        var contract = typeof(IJsonGateway).FullName!;
        await gateway.MountSchemasAsync(session, [contract], ct);
        var request = Add.Replace("IJsonGateway", contract, StringComparison.Ordinal);
        var first = await CallAsync(gateway, request).WaitAsync(ct);
        Check(first.GetProperty("result").GetInt32() == 42 && instance.AddCalls == 1);
        var accepted = server.Peers.Sessions.Single();

        // Leave the mount connected so the second request reaches the expired upstream binding.
        await UntilAsync(() => clock.HasActiveTimerAt(lifetime.Ticks), ct);
        clock.AdvanceWithoutRunningTimers(lifetime);
        var denied = await CallAsync(gateway, request).WaitAsync(ct);
        Check(denied.GetProperty("id").GetInt32() == 1 && Error(denied) == -32003);
        Check(denied.GetProperty("error").GetProperty("data").GetProperty("code").ValueEquals("Unavailable"));
        Check(session.IsActive && accepted.State == PeerSessionState.Active && !accepted.IsActive && instance.AddCalls == 1);

        clock.Advance(TimeSpan.Zero);
        await Task.WhenAll(session.Completion, accepted.Completion).WaitAsync(ct);
        Check(session.State == PeerSessionState.Closed && accepted.State == PeerSessionState.Closed);
        Check(Error(await CallAsync(gateway, request).WaitAsync(ct)) == -32601);
        Check(instance.AddCalls == 1 && server.AdmissionSnapshot == default);
    }
}
