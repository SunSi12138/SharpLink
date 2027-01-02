namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    [Arguments("utc")]
    [Arguments("timestamp")]
    [Arguments("before-rollover")]
    [Arguments("policy")]
    [Arguments("rate-policy")]
    [Arguments("weight")]
    [Arguments("cancel")]
    public async Task RateWindowCannotStartBeforeBusinessCapacityIsAvailable(string change)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var clock = new AdmissionReentryClock();
        var second = clock.TimestampFrequency;
        await using var node = SharpLinkNode.CreateBuilder().Gateway("api").AllowAnonymous("api")
            .ConfigureRuntime(runtime => runtime.UseTimeProvider(clock)).Build();
        var original = new QuotaProbe();
        await using var service = await node.CreateServiceAsync<IJsonQuotaProbe>(original, Expose.On("api"), ct);
        var rollout = change == "weight" ? await service.StageServiceAsync(new QuotaProbe(), cancellationToken: ct) : null;
        var policy = new NodeAdmissionPolicy(change == "rate-policy" ? 2 : 1, 2, 2, 2, MaxCallsPerSecond: 1);
        await node.UpdateAdmissionAsync(policy, cancellationToken: ct);
        await node.StartAsync(ct);
        var method = node.ResolveContract(typeof(IJsonQuotaProbe)).Contract.Methods.Single().MethodId;
        await using var held = await service.AcquireGatewayAsync("api", method, new("owner", null), ct);

        // At t1 either concurrency or rate is exhausted. Publish capacity
        // at t2, after the outer call sampled the timestamp at t1.
        clock.Timestamp += change is "before-rollover" or "rate-policy" ? second - 1 : second;
        Task? changed = null;
        void MakeRoom()
        {
            clock.Timestamp += second;
            if (change == "rate-policy")
                changed = node.UpdateAdmissionAsync(policy with { MaxCallsPerSecond = 2 }, cancellationToken: ct).AsTask();
            else if (change == "policy")
                changed = node.UpdateAdmissionAsync(policy with { MaxCalls = 2 }, cancellationToken: ct).AsTask();
            else
            {
                changed = held.DisposeAsync().AsTask();
                if (rollout != null)
                    changed = Task.WhenAll(changed, rollout.SetWeightAsync(100, cancellationToken: ct).AsTask());
            }
            Check(changed.IsCompletedSuccessfully, "The slot was not available inside the callback.");
            if (change == "cancel") clock.OnTimestamp = cancel.Cancel;
        }
        var identity = change == "timestamp" ? null : new SharpLinkAuthenticationContext("user", expiresAt: DateTimeOffset.MaxValue);
        if (identity == null) clock.OnTimestamp = MakeRoom;
        else clock.OnFrequency = () => clock.OnUtcNow = MakeRoom;

        if (change == "cancel")
        {
            await ExpectAsync<OperationCanceledException>(UseAsync, e => e.CancellationToken == cancel.Token);
            Check(node.AdmissionSnapshot == default, "Cancellation during resampling left a business lease.");
            await using var winner = await service.AcquireGatewayAsync("api", method, new("winner", null), ct);
        }
        else await UseAsync();
        await changed!.WaitAsync(ct);
        await held.DisposeAsync();

        if (change == "rate-policy")
        {
            await using var secondPermit = await service.AcquireGatewayAsync("api", method, new("second", null), ct);
        }
        // Neither the first tick at t2 nor the last tick before t3 is free.
        await DeniedAsync();
        clock.Timestamp += second - 1;
        await DeniedAsync();
        ++clock.Timestamp;
        await using var fresh = await service.AcquireGatewayAsync("api", method, new("fresh", null), ct);
        Check(node.AdmissionRejections is { Rate: 2, Node: 0 } && node.AdmissionSnapshot.Active == 1,
            "The replacement window did not hold exactly one permit for a full second.");

        async Task UseAsync()
        {
            await using var lease = await service.AcquireGatewayAsync("api", method, new("outer", identity), cancel.Token);
            Check(ReferenceEquals(lease.Instance, original), "Resampling reselected a different live generation.");
        }

        Task DeniedAsync() => ExpectAsync<SharpLinkException>(async () =>
        {
            await using var unexpected = await service.AcquireGatewayAsync("api", method, new("early", null), ct);
        }, e => e.Code == SharpLinkErrorCode.ResourceExhausted &&
            e.DetailCode == SharpLinkErrorDetails.ResourceExhausted.AdmissionRate);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RepeatedCapacityRacesStillObserveCancellationAndShutdown(bool stop)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var clock = new AdmissionReentryClock();
        await using var node = SharpLinkNode.CreateBuilder().Gateway("api").AllowAnonymous("api")
            .ConfigureRuntime(runtime => runtime.UseTimeProvider(clock)).Build();
        await using var service = await node.CreateServiceAsync<IJsonQuotaProbe>(new QuotaProbe(), Expose.On("api"), ct);
        await node.UpdateAdmissionAsync(new(1, 1, 1, 1, MaxCallsPerSecond: 3), cancellationToken: ct);
        await node.StartAsync(ct);
        var method = node.ResolveContract(typeof(IJsonQuotaProbe)).Contract.Methods.Single().MethodId;
        Task? shutdown = null;
        int competitors = 0;
        clock.OnTimestamp = Compete;
        void Compete()
        {
            // A call to the same generation takes and returns the only slot
            // during each of two consecutive samples. Both have a real cost.
            Check(UseAsync("inner", ct).IsCompletedSuccessfully, "The nested call failed to return its slot.");
            if (++competitors == 1) clock.OnTimestamp = Compete;
            else clock.OnTimestamp = () =>
            {
                if (stop) shutdown = node.StopAsync(TimeSpan.Zero, ct);
                else cancel.Cancel();
            };
        }

        if (stop)
        {
            await ExpectAsync<SharpLinkException>(() => UseAsync("outer", cancel.Token),
                e => e.Code == SharpLinkErrorCode.Unavailable);
            await shutdown!.WaitAsync(ct);
        }
        else
        {
            await ExpectAsync<OperationCanceledException>(() => UseAsync("outer", cancel.Token),
                e => e.CancellationToken == cancel.Token && !ct.IsCancellationRequested);
            await UseAsync("last", ct);
        }
        Check(competitors == 2 && node.AdmissionSnapshot == default && node.AdmissionRejections == default,
            "Clock retries retained a lease, spent a permit or recorded a rejection.");

        async Task UseAsync(string session, CancellationToken token)
        {
            await using var lease = await service.AcquireGatewayAsync("api", method, new(session, null), token);
        }
    }
}
