namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    [Arguments("utc")]
    [Arguments("timestamp")]
    [Arguments("frequency")]
    public async Task AdmissionClocksAllowConcurrentNodeReadsBeforeQueueingAndOnWakeup(string getter)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var clock = new AdmissionReentryClock();
        await using var node = SharpLinkNode.CreateBuilder().Gateway("api").AllowAnonymous("api")
            .ConfigureRuntime(runtime => runtime.UseTimeProvider(clock)).Build();
        await using var service = await node.CreateServiceAsync<IJsonQuotaProbe>(new QuotaProbe(), Expose.On("api"), ct);
        await node.UpdateAdmissionAsync(new(1, 1, 1, 1, MaxQueue: 1, MaxCallsPerSecond: 2), cancellationToken: ct);
        await node.StartAsync(ct);
        var method = node.ResolveContract(typeof(IJsonQuotaProbe)).Contract.Methods.Single().MethodId;
        var identity = new SharpLinkAuthenticationContext("user", expiresAt: DateTimeOffset.MaxValue);
        await using var held = await service.AcquireGatewayAsync("api", method, new("owner", null), ct);
        int completed = 0;
        Arm();
        var waiting = UseAsync();
        Check(node.AdmissionSnapshot is { Active: 1, Queued: 1 } && completed == 1,
            $"The first {getter} read blocked the concurrent admission snapshot.");
        Arm();
        await held.DisposeAsync();
        await waiting.WaitAsync(ct);
        Check(node.AdmissionSnapshot == default && completed == 2,
            $"The waiter skipped the {getter} read or held the node lock during it.");

        void Arm()
        {
            if (getter == "utc") clock.OnUtcNow = Probe;
            else if (getter == "timestamp") clock.OnTimestamp = Probe;
            else clock.OnFrequency = Probe;
        }

        void Probe()
        {
            // A same-thread snapshot can reenter the gate even when another
            // thread cannot. Bound this wait so a regression cannot hang cleanup.
            var reader = new Thread(() => _ = node.AdmissionSnapshot) { IsBackground = true };
            reader.Start();
            if (reader.Join(TimeSpan.FromSeconds(3))) ++completed;
        }

        async Task UseAsync()
        {
            await using var lease = await service.AcquireGatewayAsync("api", method, new("waiter", identity), ct);
        }
    }

    [Test]
    [Arguments("expired")]
    [Arguments("expiry-signal")]
    [Arguments("replaced")]
    public async Task RateSamplingCannotAdmitExpiredCredentialsOrSwitchGenerations(string change)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var clock = new AdmissionReentryClock();
        await using var node = SharpLinkNode.CreateBuilder().Gateway("api").AllowAnonymous("api")
            .ConfigureRuntime(runtime => runtime.UseTimeProvider(clock)).Build();
        var original = new QuotaProbe();
        var next = new QuotaProbe();
        await using var service = await node.CreateServiceAsync<IJsonQuotaProbe>(original, Expose.On("api"), ct);
        await node.UpdateAdmissionAsync(new(1, 1, 1, 1, MaxCallsPerSecond: 1), cancellationToken: ct);
        await node.StartAsync(ct);
        var method = node.ResolveContract(typeof(IJsonQuotaProbe)).Contract.Methods.Single().MethodId;
        var expiry = clock.Now.AddSeconds(1);
        var identity = new SharpLinkAuthenticationContext("user", expiresAt: expiry);
        Task<ChangeReceipt>? replacement = null;
        clock.OnFrequency = () =>
        {
            if (change == "replaced") replacement = service.ReplaceServiceAsync(next, cancellationToken: ct).AsTask();
            else if (change == "expired") clock.Now = expiry;
            else
            {
                // Deliver a native expiry wakeup after sampling but before the
                // old UTC value returns to the shared admission path.
                clock.OnUtcNow = () =>
                {
                    clock.Now = expiry;
                    node.WakeAdmissionOnSessionExpiry();
                };
            }
        };
        var code = change == "replaced" ? SharpLinkErrorCode.RouteRetired : SharpLinkErrorCode.AuthorizationDenied;
        await ExpectAsync<SharpLinkException>(async () =>
        {
            await using var unexpected = await service.AcquireGatewayAsync("api", method, new("old", identity), ct);
        }, error => error.Code == code);
        if (change == "replaced") await (await replacement!.WaitAsync(ct)).Retirement.WaitAsync(ct);
        Check(node.AdmissionSnapshot == default, "The stale attempt retained capacity.");
        await using var last = await service.AcquireGatewayAsync("api", method, new("new", null), ct);
        Check(ReferenceEquals(last.Instance, change == "replaced" ? next : original) && node.AdmissionRejections == default,
            "The stale attempt spent the last permit or the new attempt selected the wrong service.");
    }

    [Test]
    public async Task DeniedAdmissionsConsultOnlyTheClocksNeededForAuthorization()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var clock = new AdmissionReentryClock();
        await using var node = SharpLinkNode.CreateBuilder().Gateway("api").AllowAnonymous("api")
            .ConfigureRuntime(runtime => runtime.UseTimeProvider(clock)).Build();
        var exposure = Expose.On("api").RequireScope("read").RequireMethodScope(nameof(IJsonQuotaProbe.Hold), "hold");
        await using var service = await node.CreateServiceAsync<IJsonQuotaProbe>(new QuotaProbe(), exposure, ct);
        await node.StartAsync(ct);
        var method = node.ResolveContract(typeof(IJsonQuotaProbe)).Contract.Methods.Single().MethodId;
        var sampled = false;
        clock.OnUtcNow = () => sampled = true;
        clock.OnTimestamp = clock.OnFrequency = () => throw new InvalidOperationException("Unauthorized rate check.");
        await DeniedAsync(new("user", expiresAt: DateTimeOffset.MaxValue));
        Check(!sampled, "A caller outside the exposure scope reached the expiry clock.");
        await DeniedAsync(new("user", scopes: ["read"], expiresAt: DateTimeOffset.MaxValue));
        Check(sampled, "A missing method scope bypassed the credential check.");
        await DeniedAsync(new("user", scopes: ["read", "hold"], expiresAt: clock.Now));
        Check(node.AdmissionSnapshot == default && node.AdmissionRejections == default,
            "A denied request affected capacity.");
        clock.OnTimestamp = clock.OnFrequency = null;

        Task DeniedAsync(SharpLinkAuthenticationContext identity) =>
            ExpectAsync<SharpLinkException>(async () =>
            {
                await using var unexpected = await service.AcquireGatewayAsync("api", method, new("session", identity), ct);
            }, error => error.Code == SharpLinkErrorCode.AuthorizationDenied);
    }
}
