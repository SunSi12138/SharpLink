using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    public async Task CancellationDuringWakeupClockReadPreservesTheLastRatePermit()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var clock = new AdmissionReentryClock();
        await using var node = SharpLinkNode.CreateBuilder().Gateway("api").AllowAnonymous("api")
            .ConfigureRuntime(runtime => runtime.UseTimeProvider(clock)).Build();
        int activations = 0;
        await using var service = await node.CreateServiceAsync<IJsonQuotaProbe>(_ =>
        {
            Interlocked.Increment(ref activations);
            return new QuotaProbe();
        }, RpcLifetime.Call, Expose.On("api"), ct);
        var policy = new NodeAdmissionPolicy(1, 1, 1, 1, MaxQueue: 1, MaxCallsPerSecond: 2);
        await node.UpdateAdmissionAsync(policy, cancellationToken: ct);
        await node.StartAsync(ct);
        var method = node.ResolveContract(typeof(IJsonQuotaProbe)).Contract.Methods.Single().MethodId;
        await using var held = await service.AcquireGatewayAsync("api", method, new("owner", null), ct);
        var waiting = WaitAsync();
        Check(node.AdmissionSnapshot.Queued == 1 && activations == 1, "Expected one waiting call.");

        // Cancel inside the woken call's rate check, after it has checked its token.
        clock.OnTimestamp = cancel.Cancel;
        await held.DisposeAsync();
        await ExpectAsync<OperationCanceledException>(() => waiting,
            e => e.CancellationToken == cancel.Token && !ct.IsCancellationRequested);
        Check(node.AdmissionSnapshot == default && activations == 1, "The cancelled waiter activated a handler.");

        // The clock never advances. Disable queueing to make a lost permit fail immediately.
        await node.UpdateAdmissionAsync(policy with { MaxQueue = 0 }, cancellationToken: ct);
        await using var last = await service.AcquireGatewayAsync("api", method, new("next", null), ct);
        Check(activations == 2 && node.AdmissionRejections == default, "The cancelled waiter consumed rate capacity.");

        async Task WaitAsync()
        {
            await using var unexpected = await service.AcquireGatewayAsync("api", method, new("waiter", null), cancel.Token);
        }
    }

    [Test]
    public async Task QueuedGatewayRechecksCredentialExpiryAndStopWakesTheNextWaiter()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var clock = new ManualTimeProvider();
        await using var node = SharpLinkNode.CreateBuilder().Gateway("api").AllowAnonymous("api")
            .ConfigureRuntime(runtime => runtime.UseTimeProvider(clock)).Build();
        await using var service = await node.CreateServiceAsync<IJsonQuotaProbe>(new QuotaProbe(), Expose.On("api"), ct);
        await node.UpdateAdmissionAsync(new(1, 1, 1, 1, MaxQueue: 1, MaxCallsPerSecond: 2), cancellationToken: ct);
        await node.StartAsync(ct);
        var method = node.ResolveContract(typeof(IJsonQuotaProbe)).Contract.Methods.Single().MethodId;
        var identity = new SharpLinkAuthenticationContext("user", expiresAt: clock.GetUtcNow().AddMilliseconds(100));
        await using var first = await service.AcquireGatewayAsync("api", method, new("owner", null), ct);
        var expired = AttemptAsync("expired", identity);
        Check(node.AdmissionSnapshot is { Active: 1, Queued: 1, IdentityPartitions: 1 },
            "The credential was not valid when the request entered the queue.");
        clock.Advance(TimeSpan.FromMilliseconds(100));
        await first.DisposeAsync();
        await ExpectAsync<SharpLinkException>(() => expired, e => e.Code == SharpLinkErrorCode.AuthorizationDenied);
        Check(node.AdmissionSnapshot == default, "Expiry left a permit, waiter or partition behind.");

        // The clock is still in the first rate window. Only one more call can commit.
        await using var last = await service.AcquireGatewayAsync("api", method,
            new("renewed", new SharpLinkAuthenticationContext("user")), ct);
        var waiting = AttemptAsync("stopping", null);
        Check(node.AdmissionSnapshot is { Active: 1, Queued: 1 }, "The queue slot was not reusable.");
        await node.StopAsync(TimeSpan.Zero, ct);
        await ExpectAsync<SharpLinkException>(() => waiting, e => e.Code == SharpLinkErrorCode.Unavailable);
        Check(node.AdmissionSnapshot is { Active: 1, Queued: 0, IdentityPartitions: 1 },
            "Stop left a waiter or released the active handler's resources.");
        await last.DisposeAsync();
        Check(node.AdmissionSnapshot == default && node.AdmissionRejections == default,
            "Expiry or shutdown was counted as a capacity rejection or leaked a permit.");

        async Task AttemptAsync(string session, SharpLinkAuthenticationContext? auth)
        {
            await using var unexpected = await service.AcquireGatewayAsync("api", method, new(session, auth), ct);
        }
    }

    [Test]
    public async Task ReverseCallsShareAnIdentityAcrossSessionsAndReuseTheCancelledQueueSlot()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var pipe = "n5-callback-quota-" + Guid.NewGuid().ToString("N");
        await using var hub = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api").Build();
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("hub", pipe)
            .Authenticate("hub", RolloutIdentity("east", "hold"))
            .UseLimits(new() { MaxCallsPerIdentity = 1, MaxQueuedCalls = 1 }).Build();
        var probe = new QuotaProbe();
        await using var service = await client.CreateServiceAsync<IJsonQuotaProbe>(probe,
            Expose.On("hub").RequireMethodScope(nameof(IJsonQuotaProbe.Hold), "hold"), ct);
        await Task.WhenAll(hub.StartAsync(ct), client.StartAsync(ct));
        await using var one = await client.OpenSessionAsync("hub", ct);
        await using var two = await client.OpenSessionAsync("hub", ct);
        while (hub.Peers.Sessions.Count != 2) await Task.Delay(1, ct);
        var sessions = hub.Peers.Sessions;
        var first = sessions[0].GetProxy<IJsonQuotaProbe>();
        var second = sessions[1].GetProxy<IJsonQuotaProbe>();
        try
        {
            var owner = first.Hold(0, ct).AsTask();
            await probe.Started[0].Task.WaitAsync(ct);
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var waiting = second.Hold(1, cancel.Token).AsTask();
            await WaitForQueueAsync(1);
            await cancel.CancelAsync();
            await ExpectAsync<OperationCanceledException>(() => waiting, _ => !ct.IsCancellationRequested);
            await WaitForQueueAsync(0);

            var replacement = second.Hold(2, ct).AsTask();
            await WaitForQueueAsync(1);
            probe.Resume[0].SetResult();
            await probe.Started[2].Task.WaitAsync(ct);
            Check(await owner.WaitAsync(ct) == 0 && !probe.Started[1].Task.IsCompleted && probe.Peak == 1,
                "A cancelled callback ran or a second session bypassed the identity quota.");
            probe.Resume[2].SetResult();
            Check(await replacement.WaitAsync(ct) == 2, "The replacement callback did not finish.");
            while (client.AdmissionSnapshot.Active != 0) await Task.Delay(1, ct);
            Check(client.AdmissionSnapshot == default && client.AdmissionRejections == default &&
                one.IsActive && two.IsActive, "Callback cancellation leaked quota or closed a session.");
        }
        finally { foreach (var resume in probe.Resume) resume.TrySetResult(); }

        async Task WaitForQueueAsync(int size)
        {
            while (client.AdmissionSnapshot.Queued != size) await Task.Delay(1, ct);
            Check(client.AdmissionSnapshot is { Active: 1, IdentityPartitions: 1 } &&
                !probe.Started[1].Task.IsCompleted && !probe.Started[2].Task.IsCompleted,
                "A queued callback acquired a business lease.");
        }
    }
}
