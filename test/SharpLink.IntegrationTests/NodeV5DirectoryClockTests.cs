namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    [Arguments("reuse")]
    [Arguments("required")]
    [Arguments("sessions")]
    [Arguments("discovery")]
    [Arguments("gateway")]
    [Arguments("gateway-check")]
    public async Task DirectoryReadsSampleTheApplicationClockOutsideTheNodeLock(string operation)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var wire = new RecoveryWire();
        var identity = new SharpLinkAuthenticationContext("reader", expiresAt: DateTimeOffset.MaxValue);
        var verifier = SharpLinkAuthenticator.CreateServer((_, _) => ValueTask.FromResult(
            SharpLinkAuthenticationResult.Authenticate(identity)));
        var clock = new PromotionClock();
        await using var server = SharpLinkNode.CreateBuilder()
            .Listen("api", _ => ValueTask.FromResult<IServerTransportListener>(wire))
            .Authenticate("api", verifier).Gateway("local").AllowAnonymous("local").AllowDiscovery("api", "local")
            .OnPeerConnected(peer => { wire.Accepted.Writer.TryWrite(peer); return default; })
            .ConfigureRuntime(b => b.UseTimeProvider(clock)).Build();
        var builder = SharpLinkNode.CreateBuilder().Dial("hub", () => new RecoveryDialer(wire))
            .Authenticate("hub", verifier).ConfigureRuntime(b => b.UseTimeProvider(clock));
        if (operation == "required") builder.RequireContract<INodeV5Counter>("hub");
        await using var client = builder.Build();
        await using var service = await server.CreateServiceAsync<INodeV5Counter>(new Counter(1), Expose.On("api", "local"), ct);
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        await using var outgoing = await client.OpenSessionAsync("hub", ct);
        await using var incoming = await wire.Accepted.Reader.ReadAsync(ct);

        clock.Watch(operation is "reuse" or "required" or "sessions" ? client : server);
        switch (operation)
        {
            case "reuse":
            case "required":
                Check(await client.ConnectAsync("hub", ct) == outgoing, "Lost the existing session.");
                break;
            case "sessions":
                Check(client.Peers.Sessions.Single() == outgoing, "Lost the active peer.");
                break;
            case "discovery":
                Check(server.Discover(incoming, out _).Count == 1, "Missing native publication.");
                break;
            case "gateway":
                Check(service.DiscoverGateway("local", identity, out _).Count > 0, "Missing gateway publication.");
                break;
            case "gateway-check":
                Check(service.CanDiscoverGateway("local", identity), "Gateway visibility check failed.");
                break;
        }
        clock.Verify(operation);
    }

    [Test]
    public async Task DirectoryReadsObserveWithdrawalCancellationAndStopDuringClockSampling()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var wire = new RecoveryWire();
        var identity = new SharpLinkAuthenticationContext("reader", expiresAt: DateTimeOffset.MaxValue);
        var verifier = SharpLinkAuthenticator.CreateServer((_, _) => ValueTask.FromResult(
            SharpLinkAuthenticationResult.Authenticate(identity)));
        var listenerClock = new AdmissionReentryClock();
        var dialerClock = new AdmissionReentryClock();
        await using var server = SharpLinkNode.CreateBuilder()
            .Listen("api", _ => ValueTask.FromResult<IServerTransportListener>(wire))
            .Authenticate("api", verifier).Gateway("local").AllowAnonymous("local").AllowDiscovery("api", "local")
            .OnPeerConnected(peer => { wire.Accepted.Writer.TryWrite(peer); return default; })
            .ConfigureRuntime(b => b.UseTimeProvider(listenerClock)).Build();
        var dialer = new RecoveryDialer(wire);
        await using var client = SharpLinkNode.CreateBuilder().Dial("hub", () => dialer)
            .Authenticate("hub", verifier).ConfigureRuntime(b => b.UseTimeProvider(dialerClock)).Build();
        await using var service = await server.CreateServiceAsync<INodeV5Counter>(new Counter(1), Expose.On("api"), ct);
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        await using var outgoing = await client.OpenSessionAsync("hub", ct);
        await using var incoming = await wire.Accepted.Reader.ReadAsync(ct);

        // The publication and revision must come from the same side of the withdrawal.
        listenerClock.OnUtcNow = () => _ = service.RemoveServiceAsync(cancellationToken: ct).AsTask();
        var entries = server.Discover(incoming, out var revision);
        Check(entries.Count == 0 && server.Discover(incoming, out var current).Count == 0 && revision == current,
            "The discovery snapshot predated its own clock callback.");

        await using var local = await server.CreateServiceAsync<INodeV5Counter>(new Counter(2), Expose.On("local"), ct);
        listenerClock.OnUtcNow = () => _ = local.RemoveServiceAsync(cancellationToken: ct).AsTask();
        Check(!local.CanDiscoverGateway("local", identity), "Withdrawal left a vacuously visible gateway.");

        using var cancel = new CancellationTokenSource();
        dialerClock.OnUtcNow = cancel.Cancel;
        await ExpectAsync<OperationCanceledException>(() => client.ConnectAsync("hub", cancel.Token),
            error => error.CancellationToken == cancel.Token);
        Check(await client.ConnectAsync("hub", ct) == outgoing, "Observer cancellation closed a shared session.");
        Task? stop = null;
        dialerClock.OnUtcNow = () => stop = client.StopAsync(TimeSpan.Zero, ct);
        Check(client.Peers.Sessions.Count == 0, "A draining node still advertised a peer.");
        await stop!.WaitAsync(ct);
        await dialer.CheckDisconnectAsync(client, outgoing, server, incoming, ct);
    }
}
