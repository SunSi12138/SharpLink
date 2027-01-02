namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    private sealed class PromotionClock : TimeProvider
    {
        private volatile SharpLinkNode? _watch;
        private int _samples;
        private volatile bool _blocked;
        internal Action? OnUtcNow;

        internal void Watch(SharpLinkNode node) => _watch = node;

        public override DateTimeOffset GetUtcNow()
        {
            Interlocked.Exchange(ref OnUtcNow, null)?.Invoke();
            if (_watch is { } node && !_blocked)
            {
                // A same-thread read could reenter the node lock. A dedicated
                // thread needs the lock to be free, even on a busy thread pool.
                var reader = new Thread(() => node.GetChange(Guid.Empty)) { IsBackground = true };
                reader.Start();
                if (!reader.Join(TimeSpan.FromSeconds(3))) _blocked = true;
                Interlocked.Increment(ref _samples);
            }
            return DateTimeOffset.UtcNow;
        }

        internal void Verify(string side)
        {
            _watch = null;
            Check(Volatile.Read(ref _samples) != 0, $"No expiry check on the {side}.");
            Check(!_blocked, $"The {side} held the node lock while reading the application clock.");
        }
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(true, true)]
    public async Task CoordinatedPromotionCannotAdoptARevisionChangedByTheExpiryClock(bool reverse, bool onResponder)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var wire = new RecoveryWire { Initiator = (byte)(reverse ? 1 : 0) };
        var verifier = SharpLinkAuthenticator.CreateServer((_, _) => ValueTask.FromResult(
            SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext("peer", expiresAt: DateTimeOffset.MaxValue))));
        var serverBuilder = SharpLinkNode.CreateBuilder()
            .Listen("api", _ => ValueTask.FromResult<IServerTransportListener>(wire))
            .Authenticate("api", verifier)
            .OnPeerConnected(peer => { wire.Accepted.Writer.TryWrite(peer); return default; });
        var clientBuilder = SharpLinkNode.CreateBuilder().Dial("hub", () => new RecoveryDialer(wire))
            .Authenticate("hub", verifier);
        var clock = new PromotionClock();
        var sender = reverse ? serverBuilder : clientBuilder;
        var receiver = reverse ? clientBuilder : serverBuilder;
        (onResponder ? receiver : sender).ConfigureRuntime(b => b.UseTimeProvider(clock));
        RpcRollout? approved = null;
        RpcPromotionOffer? observed = null;
        Action? change = null;
        receiver.AllowCoordinatedPromotion(reverse ? "hub" : "api", (_, offer, _) =>
        {
            observed = offer;
            if (onResponder) clock.OnUtcNow = change;
            return ValueTask.FromResult(approved);
        });
        await using var server = serverBuilder.Build();
        await using var client = clientBuilder.Build();
        await using var service = await server.CreateServiceAsync<INodeV5Counter>(new Counter(1), Expose.On("api"), ct);
        await using var callback = await client.CreateServiceAsync<INodeV5Counter>(new Counter(2), Expose.On("hub"), ct);
        var initiator = reverse ? service : callback;
        var responder = reverse ? callback : service;
        var local = await initiator.StageServiceAsync(new Counter(11), cancellationToken: ct);
        approved = await responder.StageServiceAsync(new Counter(22), cancellationToken: ct);
        var contract = service.LastChange.AffectedContracts.Single();
        var localTarget = local.GetCandidateGeneration(contract);
        var remoteTarget = approved.GetCandidateGeneration(contract);
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        await using var outgoing = await client.OpenSessionAsync("hub", ct);
        await using var incoming = await wire.Accepted.Reader.ReadAsync(ct);
        var session = reverse ? incoming : outgoing;

        // The first expiry check after entry or approval runs the competing write synchronously.
        var competing = onResponder ? approved : local;
        Task<ChangeReceipt>? winner = null;
        change = () => winner = competing.SetWeightAsync(40, expectedRevision: 2, cancellationToken: ct).AsTask();
        if (!onResponder) clock.OnUtcNow = change;
        if (onResponder)
            await ExpectAsync<SharpLinkException>(() => session.PromoteTogetherAsync(local, ct).AsTask(),
                error => error.Code == SharpLinkErrorCode.RemoteError);
        else
            await ExpectAsync<RpcChangeException>(() => session.PromoteTogetherAsync(local, ct).AsTask(),
                error => error.Code == RpcChangeCode.Conflict);

        var receipt = await (winner ?? throw new InvalidOperationException("The expiry clock never ran the competing write."));
        Check(receipt.Revision == 3 && ReferenceEquals((onResponder ? responder : initiator).LastChange, receipt) &&
            (onResponder ? initiator : responder).Revision == 2 &&
            local.GetCandidateGeneration(contract) == localTarget && approved.GetCandidateGeneration(contract) == remoteTarget,
            "The promotion superseded the weight update or changed the other registration.");
        if (onResponder) return;
        Check(observed == null && session.IsActive, "A stale local proposal reached the peer or closed the session.");
        var retry = await session.PromoteTogetherAsync(local, ct);
        Check(retry.PeerReady && observed?.Revision == 3 && retry.Local.Revision == 4 && responder.Revision == 3,
            "A fresh promotion did not use the winning revision.");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CoordinatedPromotionAndRecoveryReadApplicationClocksOutsideTheNodeLock(bool recovery)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = guard.Token;
        var wire = new RecoveryWire { DropOperation = recovery ? 12 : 0 };
        var verifier = SharpLinkAuthenticator.CreateServer((_, _) => ValueTask.FromResult(
            SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext("peer", expiresAt: DateTimeOffset.MaxValue))));
        var listenerClock = new PromotionClock();
        var dialerClock = new PromotionClock();
        RpcRollout? approved = null;
        await using var server = SharpLinkNode.CreateBuilder()
            .Listen("api", _ => ValueTask.FromResult<IServerTransportListener>(wire))
            .Authenticate("api", verifier)
            .AllowCoordinatedPromotion("api", (_, _, _) => ValueTask.FromResult(approved))
            .OnPeerConnected(peer => { wire.Accepted.Writer.TryWrite(peer); return default; })
            .ConfigureRuntime(b => b.UseTimeProvider(listenerClock)).Build();
        await using var client = SharpLinkNode.CreateBuilder().Dial("hub", () => new RecoveryDialer(wire))
            .Authenticate("hub", verifier).ConfigureRuntime(b => b.UseTimeProvider(dialerClock)).Build();
        await using var service = await server.CreateServiceAsync<INodeV5Counter>(new Counter(1), Expose.On("api"), ct);
        await using var callback = await client.CreateServiceAsync<INodeV5Counter>(new Counter(2), Expose.On("hub"), ct);
        approved = await service.StageServiceAsync(new Counter(11), cancellationToken: ct);
        var local = await callback.StageServiceAsync(new Counter(22), cancellationToken: ct);
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        await using var outgoing = await client.OpenSessionAsync("hub", ct);
        await using var incoming = await wire.Accepted.Reader.ReadAsync(ct);

        void Watch()
        {
            listenerClock.Watch(server);
            dialerClock.Watch(client);
        }

        if (!recovery) Watch();
        var result = await outgoing.PromoteTogetherAsync(local, ct);
        Check(result.PeerReady == !recovery && ReferenceEquals(client.GetChange(result.Local.OperationId), result.Local),
            "The coordinated change lost its local receipt or reported the wrong remote state.");
        if (recovery)
        {
            // Both sides have committed. Dropping the last confirmation forces
            // the next handshake to verify both inventories before Ready.
            await Task.WhenAll(outgoing.Completion, incoming.Completion).WaitAsync(ct);
            Watch();
            await using var next = await client.OpenSessionAsync("hub", ct);
            await using var other = await wire.Accepted.Reader.ReadAsync(ct);
            Check(wire.Dropped == 1 && wire.Checks == 1 && client.PendingRecovery(next).Length == 0,
                "The handshake did not reconcile the interrupted promotion.");
        }
        listenerClock.Verify("listener");
        dialerClock.Verify("dialer");
    }
}
