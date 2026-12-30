using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public partial class TransportConnectionIntegrationTests
{
    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(true, true)]
    public async Task HandshakeLongerThanHeartbeatTimeoutStillAllowsImmediatePrepare(bool uds, bool checkServer)
    {
        if (uds && !Socket.OSSupportsUnixDomainSockets)
            return;

        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var clientClock = new ManualTimeProvider();
        var serverClock = new ManualTimeProvider();
        var interval = TimeSpan.FromMilliseconds(100);
        var timeout = TimeSpan.FromMilliseconds(500);
        var elapsed = TimeSpan.FromMilliseconds(600);
        var authentication = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var listener = SharpLinkServerBuilder.Create().UseTimeProvider(serverClock).UseHeartbeat(interval, timeout)
            .UseAuthenticator(SharpLinkAuthenticator.CreateServer(async (_, token) =>
            {
                authentication.TrySetResult();
                await release.Task.WaitAsync(token);
                return SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext("test"));
            })).RequireAuthentication();
        var dialer = SharpLinkClientBuilder.Create().UseTimeProvider(clientClock).UseHeartbeat(interval, timeout)
            .DisableRequestTimeout().UseAuthenticator(CreateClientAuthenticator("test"));
        var path = uds ? GetUniqueUdsPath() : null;
        try
        {
            if (path is not null)
            {
                listener.UseUds(path);
                dialer.UseUds(path);
            }
            else
            {
                listener.UseTcp(0, IPAddress.Loopback);
                dialer.UseTcp("127.0.0.1", ((IPEndPoint)listener.Transport!.LocalEndPoint!).Port);
            }

            await using var server = listener.Build();
            await server.StartAsync(ct);
            await using var client = dialer.Build();
            var connect = client.ConnectAsync(ct).AsTask();
            try
            {
                await authentication.Task.WaitAsync(ct);
                // Isolate each direction. No RPC heartbeat can run at the peer
                // until authentication and the bootstrap exchange have completed.
                if (checkServer)
                {
                    while (!serverClock.HasActiveTimerAt(interval.Ticks))
                        await Task.Delay(1, ct);
                    serverClock.Advance(elapsed);
                    while (!serverClock.HasActiveTimerAt((elapsed + interval).Ticks))
                        await Task.Delay(1, ct);
                }
                else
                    clientClock.Advance(elapsed);
            }
            finally { release.TrySetResult(); }
            await connect.WaitAsync(ct);
            var service = await PrepareServiceAsync(client, ct);
            Ensure(await service.PingAsync(41).AsTask().WaitAsync(ct) == 42,
                "successful authentication starts a fresh heartbeat window");
        }
        finally
        {
            if (path is not null)
                TryDeleteFile(path);
        }
    }
}
