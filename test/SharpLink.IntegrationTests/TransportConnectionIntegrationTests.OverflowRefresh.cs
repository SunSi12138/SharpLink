namespace SharpLink.IntegrationTests;

public partial class TransportConnectionIntegrationTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RollingRefreshDuringOverflowBindReachesThePublishedSession(bool duringReplacement)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var authenticating = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var authenticate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scanning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scan = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var heldAttempt = duringReplacement ? 2 : 1;
        var authentications = 0;
        var listener = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .DisableAutomaticServiceRegistration().EnableService<IConnectionBehaviorService>()
            .UseAuthenticator(SharpLinkAuthenticator.CreateServer(async (_, token) =>
            {
                if (Interlocked.Increment(ref authentications) == heldAttempt)
                {
                    authenticating.TrySetResult();
                    await authenticate.Task.WaitAsync(token);
                }
                return SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext("peer"));
            })).RequireAuthentication();
        var port = ((IPEndPoint)listener.Transport!.LocalEndPoint!).Port;
        await using var server = (SharpLinkServer)listener.Build();
        await server.StartAsync(ct);
        await using var client = SharpLinkClientBuilder.Create().UseRequestTimeout()
            .UseTcp("127.0.0.1", port).UseAuthenticator(CreateClientAuthenticator("peer"))
            .UseProtocol(options => options.MaxHandshakeBindEntries = 0)
            .RequireContract<IConnectionBehaviorService>().Build();

        var connect = client.ConnectAsync(ct).AsTask();
        Task<SharpLinkServerDesiredSessionPublicationResult>? publication = null;
        try
        {
            if (duringReplacement)
            {
                await connect.WaitAsync(ct);
                (await server.TryPublishDesiredSessionAsync(new() { MaxFramePayloadBytes = 256 * 1024 },
                    SharpLinkSessionRolloutMode.RollingRefresh, ct)).RequirePublished();
            }

            await authenticating.Task.WaitAsync(ct);
            // The pending handshake has pinned the old limit. Hold the general
            // scan so it cannot also notify the original connection and mask a
            // lost catch-up on the replacement. The server enqueues catch-up
            // at NotifyConnected, before its reader can acknowledge Bind.
            server._desiredSessionRolloutTestHook = async (_, token) =>
            {
                scanning.TrySetResult();
                await scan.Task.WaitAsync(token);
            };
            const int limit = 128 * 1024;
            publication = server.TryPublishDesiredSessionAsync(new() { MaxFramePayloadBytes = limit },
                SharpLinkSessionRolloutMode.RollingRefresh, ct).AsTask();
            await scanning.Task.WaitAsync(ct);
            authenticate.TrySetResult();
            await connect.WaitAsync(ct);

            ClientConnection connection;
            while (client.GetVersionConnections() is not [var ready] ||
                   !ready.TryGetConnection(out connection) || connection.Session.NegotiatedMaxFramePayloadBytes != limit)
                await Task.Delay(5, ct);

            Ensure(Volatile.Read(ref authentications) == heldAttempt + 1 &&
                   connection.Session.ContractBindOperationForDiagnostics == 1 &&
                   await client.GetProxy<IConnectionBehaviorService>().PingAsync(41).AsTask().WaitAsync(ct) == 42 &&
                   connection.Session.ContractBindOperationForDiagnostics == 1,
                "the catch-up alone replaces the stale session and its one overflow grant serves the first call");
        }
        finally
        {
            authenticate.TrySetResult();
            scan.TrySetResult();
            server._desiredSessionRolloutTestHook = null;
            await Task.WhenAll(publication ?? Task.CompletedTask, connect).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
        (await publication.WaitAsync(ct)).RequirePublished();
    }
}
