using System.IO.Pipelines;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    [Arguments("retry")]
    [Arguments("withdraw")]
    [Arguments("unsent")]
    public async Task ReverseRetryChangesSessionsOnlyBeforeSubmission(string scenario)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var clock = new ManualTimeProvider();
        var pipe = "n5-callback-retry-" + Guid.NewGuid().ToString("N");
        var verifier = SharpLinkAuthenticator.CreateServer((_, _) => ValueTask.FromResult(
            SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext("peer", "tenant", ["read"]))));
        await using var hub = SharpLinkNode.CreateBuilder().ListenPipe("a", pipe).ListenPipe("b", pipe + "b")
            .Authenticate("a", verifier).Authenticate("b", verifier).ConfigureRuntime(builder => builder.UseTimeProvider(clock))
            .UseLimits(new() { MaxIdempotentAttempts = 2 }).Build();
        await using var a = SharpLinkNode.CreateBuilder().DialPipe("out", pipe).AllowAnonymous("out")
            .ConfigureRuntime(builder => builder.UseTimeProvider(clock))
            .UseLimits(new() { MaxPayloadBytes = scenario == "unsent" ? 256 : 1024 * 1024 }).Build();
        await using var b = SharpLinkNode.CreateBuilder().DialPipe("out", pipe + "b").AllowAnonymous("out")
            .ConfigureRuntime(builder => builder.UseTimeProvider(clock)).Build();
        var first = new ObservedRead();
        var second = new ObservedRead();
        await using var left = await a.CreateServiceAsync<IObservedRead>(first, Expose.On("out"), ct);
        await using var right = await b.CreateServiceAsync<IObservedRead>(second, Expose.On("out"), ct);
        await Task.WhenAll(hub.StartAsync(ct), a.StartAsync(ct), b.StartAsync(ct));
        await Task.WhenAll(a.OpenSessionAsync("out", ct), b.OpenSessionAsync("out", ct));
        while (hub.Peers.Sessions.Count < 2) await Task.Delay(1, ct);
        var backoff = TimeSpan.FromMilliseconds(10);
        if (scenario == "unsent")
        {
            // The request cannot fit the first session. No request number
            // was assigned, so the retry can use a newly eligible session.
            first.Callback = second.Callback = new Counter(1);
            var eligible = hub.Peers.Sessions.Where(s => s.EndpointName == "a").ToArray();
            var channel = PeerChannel.Create<IObservedRead>(hub, () => eligible, null);
            var oversized = channel.Service.Read(new byte[1024], ct).AsTask();
            while (!clock.HasActiveTimerAt(backoff.Ticks) && !oversized.IsCompleted) await Task.Delay(1, ct);
            eligible = hub.Peers.Sessions.Where(s => s.EndpointName == "b").ToArray();
            clock.Advance(backoff);
            Check(await oversized.WaitAsync(ct) == 1025 && first.Executions == 0 && second.Executions == 1,
                "An unsubmitted callback could not reselect a usable session.");
            return;
        }

        // Prime both exact bindings and consume each peer's one rate permit.
        var policy = new NodeAdmissionPolicy(8, 8, 8, 8, MaxCallsPerSecond: 1);
        await a.UpdateAdmissionAsync(policy, cancellationToken: ct);
        await b.UpdateAdmissionAsync(policy, cancellationToken: ct);
        foreach (var session in hub.Peers.Sessions) await session.GetProxy<IObservedRead>().Load(ct);
        var proxy = hub.Peers.GetEndpoint("peer", "tenant", "read").CreateProxy<IObservedRead>();
        await proxy.PrepareAsync(TimeSpan.FromSeconds(5), ct);
        var pending = proxy.Service.Load(ct).AsTask();
        while (!clock.HasActiveTimerAt(backoff.Ticks) && !pending.IsCompleted) await Task.Delay(1, ct);
        Check(!pending.IsCompleted && a.AdmissionRejections.Rate + b.AdmissionRejections.Rate == 1,
            "The first callback did not reach exactly one peer.");
        bool choseA = a.AdmissionRejections.Rate == 1;
        var selected = hub.Peers.Sessions.Single(s => s.EndpointName == (choseA ? "a" : "b"));
        if (scenario == "withdraw") await selected.ReleaseBindingsAsync<IObservedRead>(ct);
        var unrestricted = policy with { MaxCallsPerSecond = int.MaxValue };
        await a.UpdateAdmissionAsync(unrestricted, cancellationToken: ct);
        await b.UpdateAdmissionAsync(unrestricted, cancellationToken: ct);
        clock.Advance(backoff);
        if (scenario == "withdraw")
        {
            await ExpectAsync<SharpLinkException>(() => pending.WaitAsync(ct), e => e.Code == SharpLinkErrorCode.Unavailable);
            Check(first.Executions == 1 && second.Executions == 1, "The retry escaped a withdrawn grant.");
        }
        else
        {
            await pending.WaitAsync(ct);
            Check((choseA ? first : second).Executions == 2 && (choseA ? second : first).Executions == 1,
                "A submitted callback changed physical sessions during backoff.");
        }
        Check((await proxy.Service.Load(ct)).Length == 4096, "The next logical call lost its eligible peer.");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RetryWithoutAReplacementPreservesUnknownDelivery(bool fixedSession)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var incoming = new Pipe();
        var outgoing = new Pipe();
        await using var remote = new DrainPipe(outgoing, incoming);
        var verifier = SharpLinkAuthenticator.CreateServer((_, _) => ValueTask.FromResult(
            SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext("peer"))));
        await using var node = SharpLinkNode.CreateBuilder().UseLimits(new() { MaxIdempotentAttempts = 2 })
            .Dial("wire", () => new DrainPipeFactory(new DrainPipe(incoming, outgoing))).Authenticate("wire", verifier).Build();
        var wire = new WirePeer(remote, ct);
        await using var peer = await OpenBudgetPeerAsync(node, wire, ct);
        var contract = node.ResolveContract(typeof(IObservedRead)).Contract;
        var proxy = fixedSession ? peer.GetProxy<IObservedRead>() : node.Peers.GetEndpoint("peer").GetProxy<IObservedRead>();
        var pending = proxy.Load(ct).AsTask();
        await wire.GrantAsync(0, 1, contract, 0x1000001);
        await wire.ReadAsync(4, 0, 1);
        // The complete request reached the peer. No terminal was received.
        peer.Abort();
        await ExpectAsync<RpcDeliveryException>(() => pending.WaitAsync(ct), e => e.OutcomeUnknown);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public Task SubmittedRetryCanReselectButCannotWaitForReconnect(bool replacementDuringBackoff)
        => CheckSubmittedRetryAsync(replacementDuringBackoff, strict: false);

    [Test]
    [NotInParallel]
    public Task SubmittedStrictRetryKeepsUncertainDeliveryWithAnUnpreparedReplacement()
        => CheckSubmittedRetryAsync(replacementDuringBackoff: true, strict: true);

    private static async Task CheckSubmittedRetryAsync(bool replacementDuringBackoff, bool strict)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var clock = new ManualTimeProvider();
        var pipe = "n5-forward-retry-" + Guid.NewGuid().ToString("N");
        var incoming = new Pipe();
        var outgoing = new Pipe();
        await using var remote = new DrainPipe(outgoing, incoming);
        var verifier = SharpLinkAuthenticator.CreateServer((_, _) => ValueTask.FromResult(
            SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext("peer"))));
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api").Build();
        var handler = new ObservedRead();
        await using var service = await server.CreateServiceAsync<IObservedRead>(handler, Expose.On("api"), ct);
        await server.StartAsync(ct);
        await using var node = SharpLinkNode.CreateBuilder().UseLimits(new() { MaxIdempotentAttempts = 2 })
            .ConfigureRuntime(b => b.UseTimeProvider(clock))
            .Dial("wire", () => new DrainPipeFactory(new DrainPipe(incoming, outgoing))).Authenticate("wire", verifier)
            .DialPipe("replacement", pipe).Authenticate("replacement", verifier).Build();
        var wire = new WirePeer(remote, ct);
        await using var peer = await OpenBudgetPeerAsync(node, wire, ct);
        var contract = node.ResolveContract(typeof(IObservedRead)).Contract;
        var handle = node.Peers.GetEndpoint("peer").CreateProxy<IObservedRead>(
            new() { RequireExplicitPreparation = strict, WaitForReconnect = !strict });
        var proxy = handle.Service;
        var timeout = TimeSpan.FromSeconds(5);
        if (strict)
        {
            var preparing = handle.PrepareAsync(timeout, ct).AsTask();
            await wire.GrantAsync(0, 1, contract, 0x1000001);
            await preparing.WaitAsync(ct);
        }
        using var samples = strict ? new FailureSamples() : null;
        var pending = proxy.Load(ct).AsTask();
        if (!strict) await wire.GrantAsync(0, 1, contract, 0x1000001);
        await wire.ReadAsync(4, 0, 1);
        peer.Abort();
        await peer.Completion.WaitAsync(ct);
        var backoff = TimeSpan.FromMilliseconds(10);
        while (!clock.HasActiveTimerAt(backoff.Ticks) && !pending.IsCompleted) await Task.Delay(1, ct);
        Check(!pending.IsCompleted, "An idempotent retry failed before its backoff.");
        if (replacementDuringBackoff) await node.OpenSessionAsync("replacement", ct);
        clock.Advance(backoff);
        if (strict)
        {
            // The first call reached the wire. Only a fresh call can report missing preparation.
            await ExpectAsync<RpcDeliveryException>(() => pending.WaitAsync(ct), e => e.OutcomeUnknown);
            await ExpectAsync<SharpLinkException>(() => proxy.Load(ct).AsTask(),
                e => e.Code == SharpLinkErrorCode.NotPrepared);
            Check(handler.Executions == 0, "A strict retry used an unprepared replacement.");
            var failures = samples!.Calls;
            Check(failures.Length == 2, "Strict retry created an extra logical call.");
            CheckFailureEvent(failures[0], SharpLinkErrorCode.Unavailable, "AwaitReply", "transport", true,
                alternateStage: "Write");
            CheckFailureEvent(failures[1], SharpLinkErrorCode.NotPrepared, "Prepare", "framework", false,
                number: 0, submitted: false);
            await handle.PrepareAsync(timeout, ct);
            Check((await proxy.Load(ct)).Length == 4096 && handler.Executions == 1,
                "The explicitly prepared replacement was unavailable.");
            return;
        }
        if (replacementDuringBackoff)
        {
            Check((await pending.WaitAsync(ct)).Length == 4096 && handler.Executions == 1,
                "An eligible replacement was unavailable at the retry boundary.");
            return;
        }

        // No candidate is ready. The completed write must not become a pre-send wait.
        await ExpectAsync<RpcDeliveryException>(() => pending.WaitAsync(ct), e => e.OutcomeUnknown);
        var next = proxy.Load(ct).AsTask();
        Check(!next.IsCompleted, "A new, unsubmitted call lost its reconnect option.");
        await node.OpenSessionAsync("replacement", ct);
        Check((await next.WaitAsync(ct)).Length == 4096 && handler.Executions == 1,
            "Reconnection replayed the old call or failed to release the fresh call.");
    }
}
