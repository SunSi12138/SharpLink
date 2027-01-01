namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    private sealed class PromotionClock : TimeProvider
    {
        private volatile SharpLinkNode? _watch;
        private int _samples;
        private volatile bool _blocked;

        internal void Watch(SharpLinkNode node) => _watch = node;

        public override DateTimeOffset GetUtcNow()
        {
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
        await using var client = SharpLinkNode.CreateBuilder().Dial("hub", () => wire)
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
