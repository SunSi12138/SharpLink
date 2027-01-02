namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    public async Task CatalogNotificationCannotSplitAWithdrawalIntoTwoDrainReceipts()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var clock = new AdmissionReentryClock();
        var wire = new RecoveryWire();
        var verifier = SharpLinkAuthenticator.CreateServer((_, _) => ValueTask.FromResult(
            SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext("reader", expiresAt: DateTimeOffset.MaxValue))));
        await using var server = SharpLinkNode.CreateBuilder()
            .Listen("api", _ => ValueTask.FromResult<IServerTransportListener>(wire))
            .Authenticate("api", verifier).AllowDiscovery("api")
            .OnPeerConnected(peer => { wire.Accepted.Writer.TryWrite(peer); return default; })
            .Gateway("local").AllowAnonymous("local")
            .ConfigureRuntime(runtime => runtime.UseTimeProvider(clock)).Build();
        await using var client = SharpLinkNode.CreateBuilder().Dial("hub", () => new RecoveryDialer(wire))
            .AllowAnonymous("hub").Build();
        await using var service = await server.CreateServiceAsync<INodeV5SessionProbe>(new SessionProbe(),
            Expose.On("api", "local"), ct);
        await Task.WhenAll(client.StartAsync(ct), server.StartAsync(ct));
        await using var session = await client.ConnectAsync("hub", ct);
        await wire.Accepted.Reader.ReadAsync(ct);
        var entry = (await session.ListSchemasAsync(ct)).Single();
        var contract = server.ResolveContract(typeof(INodeV5SessionProbe)).Contract;
        var probe = contract.Methods.Single(method => method.Name == nameof(INodeV5SessionProbe.ProbeAsync));
        var revision = service.Revision;
        await using var held = await service.AcquireGatewayAsync("local", probe.MethodId, new("local", null), ct);

        // An expiring subscriber used to trigger a clock callback after the
        // primary map was cleared but before the withdrawal receipt was stored.
        // Join from the actual notification, even if its worker runs later.
        var nested = new TaskCompletionSource<Task<ChangeReceipt>>(TaskCreationOptions.RunContinuationsAsynchronously);
        clock.OnUtcNow = () => nested.TrySetResult(service.RemoveServiceAsync(cancellationToken: ct).AsTask());
        var removed = await service.RemoveServiceAsync(cancellationToken: ct);
        var joined = await nested.Task.Unwrap().WaitAsync(ct);
        Check(!joined.Retirement.ReferencesReleased && joined.Retirement.RemainingCalls == 1,
            "A second withdrawal reported release while an old call still held the service.");
        Check(removed.OperationId == joined.OperationId && removed.Revision == revision + 1 &&
              service.Revision == removed.Revision && service.LastChange == removed &&
              removed.AffectedContracts.Single() == entry.ContractId &&
              ReferenceEquals(removed.Retirement, joined.Retirement),
            "Repeated withdrawal published a second change or lost the original retirement.");
        await held.DisposeAsync();
        await joined.Retirement.WaitAsync(ct);
        Check(removed.Retirement.ReferencesReleased && (await session.ListSchemasAsync(ct)).Count == 0,
            "The shared retirement did not finish after the last lease returned.");
    }

    [Test]
    public async Task NodeDisposalJoinsCatalogClockAfterTransportDrain()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var wire = new RecoveryWire();
        var clock = new AdmissionReentryClock();
        var verifier = SharpLinkAuthenticator.CreateServer((_, _) => ValueTask.FromResult(
            SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext("reader", expiresAt: DateTimeOffset.MaxValue))));
        await using var server = SharpLinkNode.CreateBuilder()
            .Listen("api", _ => ValueTask.FromResult<IServerTransportListener>(wire))
            .Authenticate("api", verifier).AllowDiscovery("api")
            .OnPeerConnected(peer => { wire.Accepted.Writer.TryWrite(peer); return default; })
            .ConfigureRuntime(runtime => runtime.UseTimeProvider(clock)).Build();
        await using var client = SharpLinkNode.CreateBuilder().Dial("hub", () => new RecoveryDialer(wire))
            .AllowAnonymous("hub").Build();
        await using var service = await server.CreateServiceAsync<INodeV5SessionProbe>(new SessionProbe(), Expose.On("api"), ct);
        await Task.WhenAll(client.StartAsync(ct), server.StartAsync(ct));
        await using var session = await client.ConnectAsync("hub", ct);
        var incoming = await wire.Accepted.Reader.ReadAsync(ct);
        _ = (await session.ListSchemasAsync(ct)).Single();

        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        clock.OnUtcNow = () =>
        {
            entered.TrySetResult();
            release.Wait(ct);
        };
        Task dispose;
        try
        {
            var removed = await service.RemoveServiceAsync(cancellationToken: ct);
            await entered.Task.WaitAsync(ct);
            await removed.Retirement.WaitAsync(ct);
            await server.StopAsync(TimeSpan.FromSeconds(5), ct);
            await Task.WhenAll(incoming.Completion, session.Completion).WaitAsync(ct);
            dispose = server.DisposeAsync().AsTask();
            Check(server.State == NodeState.Stopped && !server.ProducersDrained.IsCompleted && !dispose.IsCompleted,
                "The node lost the catalog callback when its transport detached.");
        }
        finally { release.Set(); }
        await dispose.WaitAsync(ct);
        Check(server.ProducersDrained.IsCompletedSuccessfully, "The catalog callback leaked its node lease.");
        Check(!wire.Accepting && server is { State: NodeState.Stopped, Fault: null, RegisteredSessionCount: 0 } &&
            client is { State: NodeState.Running, Fault: null, RegisteredSessionCount: 0 },
            "Stopping the listener retained a session or stopped the dialer.");
    }
}
