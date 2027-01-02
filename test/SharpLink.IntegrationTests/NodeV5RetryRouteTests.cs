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

    [Test]
    [NotInParallel]
    public Task RejectedReplacementBindingCannotSettleAnEarlierUnknownDelivery()
        => CheckSubmittedRetryAsync(replacementDuringBackoff: true, strict: false, withdraw: true);

    private static async Task CheckSubmittedRetryAsync(bool replacementDuringBackoff, bool strict, bool withdraw = false)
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
        using var samples = strict || withdraw ? new FailureSamples() : null;
        var pending = proxy.Load(ct).AsTask();
        if (!strict) await wire.GrantAsync(0, 1, contract, 0x1000001);
        await wire.ReadAsync(4, 0, 1);
        peer.Abort();
        await peer.Completion.WaitAsync(ct);
        var backoff = TimeSpan.FromMilliseconds(10);
        while (!clock.HasActiveTimerAt(backoff.Ticks) && !pending.IsCompleted) await Task.Delay(1, ct);
        Check(!pending.IsCompleted, "An idempotent retry failed before its backoff.");
        if (withdraw) await service.RemoveServiceAsync(cancellationToken: ct);
        if (replacementDuringBackoff) await node.OpenSessionAsync("replacement", ct);
        clock.Advance(backoff);
        if (withdraw)
        {
            await ExpectAsync<RpcDeliveryException>(() => pending.WaitAsync(ct), e => e.OutcomeUnknown);
            // A fresh call sees the actual Bind rejection. Neither Bind may
            // create a second attempt or execute business code.
            await ExpectAsync<SharpLinkException>(() => proxy.Load(ct).AsTask().WaitAsync(ct),
                e => e.Code == SharpLinkErrorCode.NotFound && e.FromPeerResult);
            var failures = samples!.Calls;
            Check(failures.Length == 2 && samples.Attempts.Length == 1 && handler.Executions == 0,
                "A failed replacement binding changed the attempt count.");
            CheckFailureEvent(failures[0], SharpLinkErrorCode.Unavailable, "AwaitReply", "transport", true,
                alternateStage: "Write");
            CheckFailureEvent(failures[1], SharpLinkErrorCode.NotFound, "Prepare", "remote", false,
                number: 0, submitted: false);
            return;
        }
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

    [Test]
    [NotInParallel]
    [Arguments("encode")]
    [Arguments("queue")]
    [Arguments("bind-timeout")]
    [Arguments("call-timeout")]
    [Arguments("cancel")]
    [Arguments("remote-admission")]
    [Arguments("remote-application")]
    [Arguments("remote-ok")]
    [Arguments("short-bind")]
    [Arguments("short-metadata")]
    [Arguments("invalid-key")]
    public async Task ReplacementPreparationAndLocalRefusalsKeepTheOriginalDelivery(string scenario)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var caller = new CancellationTokenSource();
        var ct = guard.Token;
        var clock = new ManualTimeProvider();
        var a = new Pipe();
        var b = new Pipe();
        var c = new Pipe();
        var d = new Pipe();
        await using var original = new DrainPipe(b, a);
        await using var replacement = new DrainPipe(d, c);
        var first = new WirePeer(original, ct);
        var second = new WirePeer(replacement, ct);
        var verifier = SharpLinkAuthenticator.CreateServer((_, _) => ValueTask.FromResult(
            SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext("peer"))));
        var limits = new NodeLimits
        {
            MaxIdempotentAttempts = 2,
            HandshakeTimeout = TimeSpan.FromSeconds(1),
            CallTimeout = scenario == "call-timeout" ? TimeSpan.FromMilliseconds(100) : TimeSpan.FromSeconds(30)
        };
        await using var node = SharpLinkNode.CreateBuilder().UseLimits(limits)
            .ConfigureRuntime(builder => builder.UseTimeProvider(clock))
            .Dial("wire", () => new DrainPipeFactory(new DrainPipe(a, b))).Authenticate("wire", verifier)
            .Dial("next", () => new DrainPipeFactory(new DrainPipe(c, d))).Authenticate("next", verifier).Build();
        await using var peer = await OpenBudgetPeerAsync(node, first, ct);
        var contract = node.ResolveContract(typeof(IObservedRead)).Contract;
        var proxy = node.Peers.GetEndpoint("peer").GetProxy<IObservedRead>();
        using var samples = new FailureSamples();
        // 240 bytes fit the negotiated body on their own but exceed it
        // together with the request prefix. 1024 fails before queueing.
        var remote = scenario is "remote-admission" or "remote-application" or "remote-ok";
        var pending = proxy.Read(new byte[remote ? 1 : scenario == "queue" ? 240 : 1024], caller.Token).AsTask();
        await first.GrantAsync(0, 1, contract, 0x1000001);
        await first.ReadAsync(4, 0, 1);
        peer.Abort();
        await peer.Completion.WaitAsync(ct);
        var backoff = TimeSpan.FromMilliseconds(10);
        while (!clock.HasActiveTimerAt(backoff.Ticks) && !pending.IsCompleted) await Task.Delay(1, ct);
        Check(!pending.IsCompleted, "The submitted attempt did not reach backoff.");

        var opening = node.OpenSessionAsync("next", ct);
        byte[] hello = [.. WireHello(3), 1, 0, 0, 0, 0, 0];
        (await second.ReadAsync(0, 0, 0)).End(hello);
        BinaryPrimitives.WriteInt32LittleEndian(hello.AsSpan(18), 256);
        await second.WriteAsync(1, 0, 0, hello);
        (await second.ReadAsync(16, 0, 0)).End([3, 0, 0, 0, 0, 0]);
        await second.QueryAsync(1, 0, 3, []);
        await using var next = await opening.WaitAsync(ct);
        clock.Advance(backoff);
        if (scenario is "short-bind" or "short-metadata" or "invalid-key")
        {
            byte[] invalid = scenario switch
            {
                "short-bind" => new byte[8],
                "short-metadata" => [.. new byte[6], 1, 0, 1],
                _ => [.. new byte[6], 1, 0, 0, 0]
            };
            await second.ReadAsync(2, 0, 1);
            await second.WriteAsync(3, 0, 1, invalid);
            await ExpectAsync<RpcDeliveryException>(() => pending.WaitAsync(ct), e => e.OutcomeUnknown);

            // A fresh call has no prior delivery to protect. It must see
            // the malformed grant and must not send a business request.
            var fresh = proxy.Read(new byte[1], ct).AsTask();
            await second.ReadAsync(2, 0, 2);
            await second.WriteAsync(3, 0, 2, invalid);
            await ExpectAsync<SharpLinkException>(() => fresh.WaitAsync(ct),
                e => e.Code == SharpLinkErrorCode.ProtocolViolation && !e.FromPeerResult);
            Check(samples.Attempts.Length == 1 && samples.Calls.Length == 2, "A rejected Bind created an attempt.");
            CheckFailureEvent(samples.Calls[0], SharpLinkErrorCode.Unavailable, "AwaitReply", "transport", true,
                alternateStage: "Write");
            CheckFailureEvent(samples.Calls[1], SharpLinkErrorCode.ProtocolViolation, "Prepare", "framework", false,
                number: 0, submitted: false);
            return;
        }
        if (remote)
        {
            await second.GrantAsync(0, 1, contract, 0x1000001);
            await second.ReadAsync(4, 0, 1);
            if (scenario == "remote-ok")
            {
                await second.WriteAsync(5, 0, 1, [.. new byte[8], .. I32(42)]);
                Check(await pending.WaitAsync(ct) == 42 && samples.Attempts.Length == 2 &&
                    !samples.Calls.Single().Events.Any(e => e.Name == "rpc.failure"),
                    "The first disconnect replaced the definitive successful retry.");
                return;
            }
            if (scenario == "remote-application")
            {
                // Same status and detail, without the pre-execution marker.
                await second.WriteAsync(5, 0, 1, [9, 0, 0, 0, 5, 0, 0, 0]);
                await ExpectAsync<SharpLinkException>(() => pending.WaitAsync(ct),
                    e => e.FromPeerResult && e.Code == SharpLinkErrorCode.ResourceExhausted &&
                        e.DetailCode == SharpLinkErrorDetails.ResourceExhausted.AdmissionRate);
                CheckFailureEvent(samples.Calls.Single(), SharpLinkErrorCode.ResourceExhausted, "RemoteReply", "remote",
                    true, SharpLinkErrorDetails.ResourceExhausted.AdmissionRate, number: 2);
                Check(samples.Attempts.Length == 2, "An application rejection lost an attempt.");
                CheckFailureEvent(samples.Attempts[1], SharpLinkErrorCode.ResourceExhausted, "RemoteReply", "remote",
                    false, SharpLinkErrorDetails.ResourceExhausted.AdmissionRate, number: 2);
                return;
            }
            // An explicit admission refusal only proves the second attempt did not execute.
            await second.WriteAsync(5, 0, 1, [9, 0, 0, 0, 5, 0, 0, 0, 1]);
            await ExpectAsync<RpcDeliveryException>(() => pending.WaitAsync(ct), e => e.OutcomeUnknown);
            CheckFailureEvent(samples.Calls.Single(), SharpLinkErrorCode.Unavailable, "AwaitReply", "transport", true,
                alternateStage: "Write");
            Check(samples.Attempts.Length == 2, "A rejected replay lost an attempt.");
            CheckFailureEvent(samples.Attempts[1], SharpLinkErrorCode.ResourceExhausted, "Admission", "remote", false,
                SharpLinkErrorDetails.ResourceExhausted.AdmissionRate, number: 2);
            return;
        }
        if (scenario is "queue" or "encode")
            await second.GrantAsync(0, 1, contract, 0x1000001);
        else
        {
            await second.ReadAsync(2, 0, 1);
            while (!clock.HasActiveTimerAt(limits.CallTimeout.Ticks) && !pending.IsCompleted) await Task.Delay(1, ct);
            Check(!pending.IsCompleted, "The replacement Bind did not wait for its receipt.");
            if (scenario == "cancel")
            {
                caller.Cancel();
                await ExpectAsync<OperationCanceledException>(() => pending.WaitAsync(ct), e => e.CancellationToken == caller.Token);
                return;
            }
            if (scenario == "call-timeout")
            {
                clock.Advance(limits.CallTimeout - backoff);
                await ExpectAsync<SharpLinkException>(() => pending.WaitAsync(ct), e => e.Code == SharpLinkErrorCode.DeadlineExceeded);
                return;
            }
            clock.Advance(limits.HandshakeTimeout);
        }
        await ExpectAsync<RpcDeliveryException>(() => pending.WaitAsync(ct), e => e.OutcomeUnknown);
        CheckFailureEvent(samples.Calls.Single(), SharpLinkErrorCode.Unavailable, "AwaitReply", "transport", true,
            alternateStage: "Write");
        var attempts = samples.Attempts;
        if (scenario == "bind-timeout")
            Check(attempts.Length == 1, "Binding timeout was counted as a business attempt.");
        else
        {
            Check(attempts.Length == 2, "A local refusal lost its own attempt.");
            var queue = scenario == "queue";
            CheckFailureEvent(attempts[1], SharpLinkErrorCode.ResourceExhausted, queue ? "Queue" : "Encode", "framework",
                false, queue ? SharpLinkErrorDetails.ResourceExhausted.SendQueueCapacity : 0, number: 2, submitted: false);
            await second.WriteAsync(14, 1, 1, [42]);
            (await second.ReadAsync(15, 1, 1)).End([42]);
        }
    }
}
