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

    [Test]
    public async Task QueuedRateWaitersKeepOneIdentityPartitionBetweenPhysicalLeases()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await using var node = SharpLinkNode.CreateBuilder().Gateway("api").AllowAnonymous("api")
            .ConfigureRuntime(runtime => runtime.UseTimeProvider(new ManualTimeProvider())).Build();
        await using var service = await node.CreateServiceAsync<IJsonQuotaProbe>(new QuotaProbe(), Expose.On("api"), ct);
        var policy = new NodeAdmissionPolicy(1, 1, 1, 1, MaxQueue: 2, MaxCallsPerSecond: 1, MaxActiveIdentities: 1);
        await node.UpdateAdmissionAsync(policy, cancellationToken: ct);
        await node.StartAsync(ct);
        var method = node.ResolveContract(typeof(IJsonQuotaProbe)).Contract.Methods.Single().MethodId;

        await using var owner = await service.AcquireGatewayAsync("api", method, new("owner", null), ct);
        var first = UseAsync("first", cancel.Token);
        var last = UseAsync("last", ct);
        await owner.DisposeAsync();
        Check(node.AdmissionSnapshot is { Active: 0, Queued: 2, IdentityPartitions: 1 },
            "Physical release evicted an identity with two rate waiters.");
        await cancel.CancelAsync();
        await ExpectAsync<OperationCanceledException>(() => first, _ => !ct.IsCancellationRequested);
        Check(node.AdmissionSnapshot is { Active: 0, Queued: 1, IdentityPartitions: 1 },
            "One cancellation evicted another session's partition.");

        // The clock is frozen. Allow just one more admission in the same window.
        await node.UpdateAdmissionAsync(policy with { MaxCallsPerSecond = 2 }, cancellationToken: ct);
        await last.WaitAsync(ct);
        Check(node.AdmissionSnapshot == default && node.AdmissionRejections == default,
            "The last waiter retained a partition or consumed an extra permit.");

        async Task UseAsync(string session, CancellationToken token)
        {
            await using var lease = await service.AcquireGatewayAsync("api", method, new(session, null), token);
            Check(node.AdmissionSnapshot is { Active: 1, Queued: 0, IdentityPartitions: 1 },
                "A waiter acquired a duplicate partition.");
        }
    }

    [Test]
    public async Task CancellingTheLastMethodWaiterReturnsItsPartitionAndWakesAnotherTenant()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await using var node = SharpLinkNode.CreateBuilder().Gateway("api").AllowAnonymous("api")
            .ConfigureRuntime(runtime => runtime.UseTimeProvider(new ManualTimeProvider())).Build();
        await using var service = await node.CreateServiceAsync<INodeV5Counter>(new Counter(1), Expose.On("api"), ct);
        var policy = new NodeAdmissionPolicy(4, 4, 1, 4, MaxQueue: 2, MaxCallsPerSecond: 3, MaxActiveIdentities: 3);
        await node.UpdateAdmissionAsync(policy, cancellationToken: ct);
        await node.StartAsync(ct);
        var methods = node.ResolveContract(typeof(INodeV5Counter)).Contract.Methods;
        var count = methods.Single(m => m.Name == "Count").MethodId;
        var add = methods.Single(m => m.Name == "Add").MethodId;
        var north = new SharpLinkAuthenticationContext("user", "north");
        await using var blocker = await service.AcquireGatewayAsync("api", count, new("blocker", null), ct);
        await using var owner = await service.AcquireGatewayAsync("api", add, new("owner", north), ct);
        var waiting = UseAsync("waiting", count, north, cancel.Token);
        await owner.DisposeAsync();
        await node.UpdateAdmissionAsync(policy with { MaxActiveIdentities = 2 }, cancellationToken: ct);
        var other = UseAsync("other", add, new SharpLinkAuthenticationContext("user", "south"), ct);
        Check(!other.IsCompleted && node.AdmissionSnapshot is { Active: 1, Queued: 2, IdentityPartitions: 2 },
            "A new tenant displaced an admitted partition or claimed one by queueing.");

        // Count stays busy. Only cancellation of its last north waiter can free a partition for Add.
        await cancel.CancelAsync();
        await ExpectAsync<OperationCanceledException>(() => waiting, _ => !ct.IsCancellationRequested);
        await other.WaitAsync(ct);
        Check(node.AdmissionSnapshot is { Active: 1, Queued: 0, IdentityPartitions: 1 },
            "The waiting tenant did not return its partition.");
        await blocker.DisposeAsync();
        Check(node.AdmissionSnapshot == default && node.AdmissionRejections == default,
            "Tightening or cancellation leaked admission capacity.");

        async Task UseAsync(string session, long method, SharpLinkAuthenticationContext identity, CancellationToken token)
        {
            await using var lease = await service.AcquireGatewayAsync("api", method, new(session, identity), token);
        }
    }

    [Test]
    public async Task NativeExpiryReturnsAQueuedIdentityPartitionWhileTheBlockedMethodStaysBusy()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var clock = new ManualTimeProvider();
        var lifetime = TimeSpan.FromMilliseconds(100);
        var north = new SharpLinkAuthenticationContext("user", "north", expiresAt: clock.GetUtcNow() + lifetime);
        var verifier = SharpLinkAuthenticator.CreateServer((_, _) => ValueTask.FromResult(
            SharpLinkAuthenticationResult.Authenticate(north)));
        var credentials = SharpLinkAuthenticator.CreateClient(_ => ValueTask.FromResult<ReadOnlyMemory<byte>>(new byte[] { 1 }));
        var pipe = "n5-expiring-admission-" + Guid.NewGuid().ToString("N");
        await using var node = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).Authenticate("api", verifier)
            .Gateway("local").AllowAnonymous("local").ConfigureRuntime(runtime => runtime.UseTimeProvider(clock)).Build();
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("hub", pipe).UseCredentials("hub", credentials).Build();
        await using var service = await node.CreateServiceAsync<INodeV5Counter>(
            new Counter(1), Expose.On("api", "local"), ct);
        await node.UpdateAdmissionAsync(new(4, 4, 1, 4, MaxQueue: 2, MaxCallsPerSecond: 3, MaxActiveIdentities: 2),
            cancellationToken: ct);
        await Task.WhenAll(node.StartAsync(ct), client.StartAsync(ct));
        await using var session = await client.OpenSessionAsync("hub", ct);
        var methods = node.ResolveContract(typeof(INodeV5Counter)).Contract.Methods;
        var add = methods.Single(m => m.Name == "Add").MethodId;
        var count = methods.Single(m => m.Name == "Count").MethodId;
        await using var blocker = await service.AcquireGatewayAsync("local", add, new("blocker", null), ct);
        await using var owner = await service.AcquireGatewayAsync("local", count, new("owner", north), ct);
        var waiting = session.GetProxy<INodeV5Counter>().Add(41, ct).AsTask();
        while (node.AdmissionSnapshot.Queued != 1) await Task.Delay(1, ct);

        // Wait for the native waiter to recheck its credential after the owner's
        // release. No further capacity change or rate timer can wake it.
        var reads = clock.UtcNowReadCount;
        await owner.DisposeAsync();
        while (clock.UtcNowReadCount == reads) await Task.Delay(1, ct);
        var other = UseCountAsync();
        Check(node.AdmissionSnapshot is { Active: 1, Queued: 2, IdentityPartitions: 2 },
            "Another tenant did not wait for the retained partition.");
        clock.Advance(lifetime);
        await ExpectAsync<SharpLinkException>(() => waiting.WaitAsync(ct), e => e.Code == SharpLinkErrorCode.AuthorizationDenied);
        await other.WaitAsync(ct);
        Check(node.AdmissionSnapshot is { Active: 1, Queued: 0, IdentityPartitions: 1 } && node.AdmissionRejections == default,
            "Expiry stranded the other tenant or released the unrelated handler.");
        await blocker.DisposeAsync();
        Check(node.AdmissionSnapshot == default, "A partition survived physical cleanup.");

        async Task UseCountAsync()
        {
            await using var lease = await service.AcquireGatewayAsync("local", count,
                new("other", new SharpLinkAuthenticationContext("user", "south")), ct);
        }
    }

    [Test]
    public async Task ExpiryRejectsAQueuedReverseCallButDrainsTheAdmittedCallback()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var clock = new ManualTimeProvider();
        var lifetime = TimeSpan.FromMilliseconds(100);
        var verifier = SharpLinkAuthenticator.CreateServer((_, _) => ValueTask.FromResult(
            SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext("peer",
                expiresAt: clock.GetUtcNow() + lifetime))));
        var pipe = "n5-expiring-callback-" + Guid.NewGuid().ToString("N");
        await using var hub = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api").Build();
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("hub", pipe).Authenticate("hub", verifier)
            .ConfigureRuntime(runtime => runtime.UseTimeProvider(clock))
            .UseLimits(new() { MaxCallsPerIdentity = 1, MaxQueuedCalls = 1 }).Build();
        var probe = new QuotaProbe();
        await using var service = await client.CreateServiceAsync<IJsonQuotaProbe>(probe, Expose.On("hub"), ct);
        await Task.WhenAll(hub.StartAsync(ct), client.StartAsync(ct));
        await using var session = await client.OpenSessionAsync("hub", ct);
        while (hub.Peers.Sessions.Count == 0) await Task.Delay(1, ct);
        var remote = hub.Peers.Sessions.Single();
        var proxy = remote.GetProxy<IJsonQuotaProbe>();
        try
        {
            var admitted = proxy.Hold(0, ct).AsTask();
            await probe.Started[0].Task.WaitAsync(ct);
            var queued = proxy.Hold(1, ct).AsTask();
            while (client.AdmissionSnapshot.Queued != 1) await Task.Delay(1, ct);
            clock.Advance(lifetime);
            await ExpectAsync<SharpLinkException>(() => queued.WaitAsync(ct), e => e.Code == SharpLinkErrorCode.AuthorizationDenied);
            Check(!admitted.IsCompleted && !probe.Started[1].Task.IsCompleted &&
                client.AdmissionSnapshot is { Active: 1, Queued: 0, IdentityPartitions: 1 },
                "Expiry cancelled the live callback or admitted the queued one.");
            probe.Resume[0].SetResult();
            Check(await admitted.WaitAsync(ct) == 0, "The callback lost its response during drain.");
            await Task.WhenAll(session.Completion, remote.Completion).WaitAsync(ct);
            Check(client.AdmissionSnapshot == default && probe.Active == 0, "Expired callback retained a lease.");
            await ExpectAsync<SharpLinkException>(() => proxy.Hold(2, ct).AsTask(),
                e => e.Code == SharpLinkErrorCode.Unavailable);
        }
        finally { foreach (var resume in probe.Resume) resume.TrySetResult(); }
    }
}
