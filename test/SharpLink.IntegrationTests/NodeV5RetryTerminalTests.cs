using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test, NotInParallel]
    public Task CallerCancellationWinsBeforeRejectingAnUnaffordableBackoff()
        => CheckRetryDecisionAsync(91, 0);

    [Test, NotInParallel]
    [Arguments(91, 10)]
    [Arguments(100, 0)]
    [Arguments(101, 0)]
    public Task RetryDecisionKeepsTheFirstCauseWhenBothCancellationAndDeadlineAreVisible(
        int beforeCancellation, int afterCancellation)
        => CheckRetryDecisionAsync(beforeCancellation, afterCancellation);

    private static async Task CheckRetryDecisionAsync(int beforeCancellation, int afterCancellation)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        using var caller = new CancellationTokenSource();
        var clock = new ManualTimeProvider();
        var pipe = "n5-cancel-backoff-" + Guid.NewGuid().ToString("N");
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("in", pipe).AllowAnonymous("in")
            .ConfigureRuntime(b => b.UseTimeProvider(clock)).Build();
        var handler = new ObservedRead();
        await using var service = await server.CreateServiceAsync<IObservedRead>(handler, Expose.On("in"), ct);
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("out", pipe).AllowAnonymous("out")
            .UseLimits(new() { CallTimeout = TimeSpan.FromMilliseconds(100), MaxIdempotentAttempts = 2 })
            .ConfigureRuntime(b => b.UseTimeProvider(clock)).Build();
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        await server.UpdateAdmissionAsync(new(8, 8, 8, 8, MaxCallsPerSecond: 1), cancellationToken: ct);
        await using var session = await client.OpenSessionAsync("out", ct);
        var proxy = session.GetProxy<IObservedRead>();
        await proxy.Load(ct);

        // The refusal is final for this attempt. Cross the logical cutoff on
        // either side of cancellation, before the ten millisecond retry decision.
        using var samples = new FailureSamples(activity =>
        {
            if (activity.OperationName != "rpc.attempt" || caller.IsCancellationRequested) return;
            clock.Advance(TimeSpan.FromMilliseconds(beforeCancellation));
            caller.Cancel();
            clock.Advance(TimeSpan.FromMilliseconds(afterCancellation));
        });
        bool expiredFirst = beforeCancellation >= 100;
        if (expiredFirst)
            await ExpectAsync<SharpLinkException>(() => proxy.Load(caller.Token).AsTask().WaitAsync(ct),
                error => error.Code == SharpLinkErrorCode.DeadlineExceeded);
        else
            await ExpectAsync<OperationCanceledException>(() => proxy.Load(caller.Token).AsTask().WaitAsync(ct),
                error => error.CancellationToken == caller.Token);
        Check(caller.IsCancellationRequested &&
            clock.GetTimestamp() == TimeSpan.FromMilliseconds(beforeCancellation + afterCancellation).Ticks &&
            handler.Executions == 1 && server.AdmissionRejections.Rate == 1,
            "The clock missed the decision boundary or a retry reached the service.");
        CheckFailureEvent(samples.Attempts.Single(), SharpLinkErrorCode.ResourceExhausted, "Admission", "remote",
            false, SharpLinkErrorDetails.ResourceExhausted.AdmissionRate);
        CheckFailureEvent(samples.Calls.Single(),
            expiredFirst ? SharpLinkErrorCode.DeadlineExceeded : SharpLinkErrorCode.Cancelled,
            "Backoff", expiredFirst ? "deadline" : "caller", false);
    }

    [Test, NotInParallel]
    public async Task WithdrawnReverseRetryAfterAdmissionRefusalKeepsTheFirstUnknownDelivery()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var clock = new ManualTimeProvider();
        var pipe = "n5-retry-reverse-" + Guid.NewGuid().ToString("N");
        var accepted = new TaskCompletionSource<PeerSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var verifier = SharpLinkAuthenticator.CreateServer((_, _) => ValueTask.FromResult(
            SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext("peer"))));
        await using var client = SharpLinkNode.CreateBuilder().UseLimits(new() { MaxIdempotentAttempts = 3 })
            .ConfigureRuntime(b => b.UseTimeProvider(clock))
            .DialPipe("out", pipe).Authenticate("out", verifier)
            .ListenPipe("back", pipe + "-back").Authenticate("back", verifier)
            .OnPeerConnected(peer =>
            {
                if (peer.TransportRole == PeerTransportRole.Listener) accepted.TrySetResult(peer);
                return default;
            }).Build();
        await using var server = SharpLinkNode.CreateBuilder().ConfigureRuntime(b => b.UseTimeProvider(clock))
            .ListenPipe("in", pipe).AllowAnonymous("in")
            .DialPipe("return", pipe + "-back").AllowAnonymous("return").Build();
        var held = new HeldInbound();
        var handler = new ObservedRead { Callback = held };
        await using var service = await server.CreateServiceAsync<IObservedRead>(handler, Expose.On("in", "return"), ct);
        await Task.WhenAll(client.StartAsync(ct), server.StartAsync(ct));
        var policy = new NodeAdmissionPolicy(8, 8, 8, 8, MaxCallsPerSecond: 1);
        await server.UpdateAdmissionAsync(policy, cancellationToken: ct);
        var first = await client.OpenSessionAsync("out", ct);
        var proxy = client.Peers.GetEndpoint("peer").GetProxy<IObservedRead>();
        using var samples = new FailureSamples();
        var pending = proxy.Read([42], ct).AsTask();
        try
        {
            // Execution consumes the sole rate permit. Close the caller's
            // session before allowing the service to produce any response.
            await held.Entered.Task.WaitAsync(ct);
            await first.DisposeAsync().AsTask().WaitAsync(ct);
        }
        finally { held.Release.TrySetResult(); }

        await WaitForBackoffAsync(10);
        await using var returning = await server.OpenSessionAsync("return", ct);
        var replacement = await accepted.Task.WaitAsync(ct);
        clock.Advance(TimeSpan.FromMilliseconds(10));
        await WaitForBackoffAsync(20);
        Check(handler.Executions == 1 && server.AdmissionRejections.Rate == 1,
            "The replacement did not explicitly refuse the second attempt.");

        // A third attempt must stay on this exact grant. Its withdrawal
        // cannot establish whether the first, disconnected attempt ran.
        await replacement.ReleaseBindingsAsync<IObservedRead>(ct);
        await server.UpdateAdmissionAsync(policy with { MaxCallsPerSecond = int.MaxValue }, cancellationToken: ct);
        clock.Advance(TimeSpan.FromMilliseconds(20));
        await ExpectAsync<RpcDeliveryException>(() => pending.WaitAsync(ct), error => error.OutcomeUnknown);
        var attempts = samples.Attempts;
        Check(attempts.Length == 2 && handler.Executions == 1 && replacement.IsActive,
            "The withdrawn retry ran again or closed the replacement session.");
        CheckFailureEvent(attempts[0], SharpLinkErrorCode.Unavailable, "AwaitReply", "transport", true,
            alternateStage: "Write");
        CheckFailureEvent(attempts[1], SharpLinkErrorCode.ResourceExhausted, "Admission", "remote", false,
            SharpLinkErrorDetails.ResourceExhausted.AdmissionRate, number: 2);
        CheckFailureEvent(samples.Calls.Single(), SharpLinkErrorCode.Unavailable, "AwaitReply", "transport", true,
            alternateStage: "Write");
        Check(await proxy.Read([42], ct).AsTask().WaitAsync(ct) == 1 && handler.Executions == 2,
            "A fresh call could not bind to the replacement.");

        async Task WaitForBackoffAsync(int milliseconds)
        {
            var due = clock.GetTimestamp() + TimeSpan.FromMilliseconds(milliseconds).Ticks;
            while (!clock.HasActiveTimerAt(due) && !pending.IsCompleted) await Task.Delay(1, ct);
            Check(!pending.IsCompleted, $"The call ended before the {milliseconds} ms retry delay.");
        }
    }
}
