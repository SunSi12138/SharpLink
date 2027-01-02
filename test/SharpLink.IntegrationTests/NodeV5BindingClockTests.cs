namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    private sealed class BindingClock : TimeProvider
    {
        internal Action? OnUtcNow, OnCreateTimer;

        public override DateTimeOffset GetUtcNow()
        {
            Interlocked.Exchange(ref OnUtcNow, null)?.Invoke();
            return DateTimeOffset.UtcNow;
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Interlocked.Exchange(ref OnCreateTimer, null)?.Invoke();
            return base.CreateTimer(callback, state, dueTime, period);
        }
    }

    [Test]
    [Arguments("cached")]
    [Arguments("final")]
    [Arguments("exchange")]
    [Arguments("timer")]
    [Arguments("cancel")]
    [Arguments("drain")]
    [Arguments("stop")]
    public async Task BindingClocksAllowInvalidationAndRecheckRequiredSessionState(string operation)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var wire = new RecoveryWire();
        var clock = new BindingClock();
        // Even without expiry the first Bind arms an application timer.
        var identity = new SharpLinkAuthenticationContext("reader",
            expiresAt: operation == "timer" ? null : DateTimeOffset.MaxValue);
        var verifier = SharpLinkAuthenticator.CreateServer((_, _) => ValueTask.FromResult(
            SharpLinkAuthenticationResult.Authenticate(identity)));
        await using var server = SharpLinkNode.CreateBuilder()
            .Listen("api", _ => ValueTask.FromResult<IServerTransportListener>(wire))
            .Authenticate("api", verifier)
            .OnPeerConnected(peer => { wire.Accepted.Writer.TryWrite(peer); return default; }).Build();
        var dialer = new RecoveryDialer(wire);
        var builder = SharpLinkNode.CreateBuilder().Dial("hub", () => dialer)
            .Authenticate("hub", verifier).ConfigureRuntime(b => b.UseTimeProvider(clock));
        var cold = operation is "exchange" or "timer";
        if (!cold) builder.RequireContract<INodeV5Counter>("hub");
        await using var client = builder.Build();
        await using var service = await server.CreateServiceAsync<INodeV5Counter>(new Counter(1), Expose.On("api"), ct);
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        await using var peer = await client.OpenSessionAsync("hub", ct);
        await using var incoming = await wire.Accepted.Reader.ReadAsync(ct);

        bool completed = false;
        void Probe()
        {
            // A catalog commit needs this same lock even for an unrelated contract.
            // Bound the wait so the old lock inversion fails without hanging the test.
            var writer = new Thread(() => peer.Invalidate([])) { IsBackground = true };
            writer.Start();
            completed = writer.Join(TimeSpan.FromSeconds(3));
        }
        if (cold)
        {
            if (operation == "timer") clock.OnCreateTimer = Probe;
            else clock.OnUtcNow = () => clock.OnUtcNow = Probe;
            var descriptor = client.ResolveContract(typeof(INodeV5Counter)).Contract;
            var view = new ContractView(descriptor.ContractId, default, descriptor.Methods);
            var pending = peer.Bind(view);
            Check(ReferenceEquals(pending, peer.Bind(view)), "A second observer started a separate exchange.");
            await pending.WaitAsync(ct);
        }
        else
        {
            using var cancel = new CancellationTokenSource();
            Task? closing = null;
            // Selection, cached Bind, then final validation of the required grant.
            clock.OnUtcNow = () => clock.OnUtcNow = OnLookup;
            void OnLookup()
            {
                if (operation == "cached") Probe();
                else clock.OnUtcNow = () =>
                {
                    if (operation == "cancel") cancel.Cancel();
                    else if (operation == "drain") closing = peer.InitiateGoAwayAsync(ct).AsTask();
                    else if (operation == "stop") closing = client.StopAsync(TimeSpan.Zero, ct);
                    else Probe();
                };
            }

            if (operation == "cancel")
            {
                await ExpectAsync<OperationCanceledException>(() => client.ConnectAsync("hub", cancel.Token),
                    error => error.CancellationToken == cancel.Token);
                Check(await client.ConnectAsync("hub", ct) == peer, "Cancellation retired a shared grant.");
                return;
            }
            if (operation is "drain" or "stop")
            {
                try
                {
                    await ExpectAsync<SharpLinkException>(() => client.ConnectAsync("hub", ct),
                        error => error.Code == SharpLinkErrorCode.Unavailable);
                    Check(closing != null, "The clock never initiated shutdown.");
                }
                finally
                {
                    // Observe shutdown even if the assertion about session reuse fails.
                    if (closing != null) await closing.WaitAsync(ct);
                }
                await dialer.CheckDisconnectAsync(client, peer, server, incoming, ct, stopped: operation == "stop");
                return;
            }
            Check(await client.ConnectAsync("hub", ct) == peer, "The required binding lost its session.");
        }
        Check(completed, $"The {operation} clock did not permit concurrent invalidation.");
    }
}
