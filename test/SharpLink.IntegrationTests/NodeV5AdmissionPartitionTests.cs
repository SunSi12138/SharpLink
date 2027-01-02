namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    private sealed class AdmissionReentryClock : TimeProvider
    {
        internal Action? OnTimestamp, OnUtcNow, OnFrequency;
        internal DateTimeOffset Now = DateTimeOffset.UnixEpoch;
        internal long Timestamp = 1;

        public override long TimestampFrequency
        {
            get
            {
                Interlocked.Exchange(ref OnFrequency, null)?.Invoke();
                return base.TimestampFrequency;
            }
        }

        public override long GetTimestamp()
        {
            var sample = Timestamp;
            Interlocked.Exchange(ref OnTimestamp, null)?.Invoke();
            return sample;
        }

        public override DateTimeOffset GetUtcNow()
        {
            var sample = Now;
            Interlocked.Exchange(ref OnUtcNow, null)?.Invoke();
            return sample;
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ReentrantAdmissionCannotSpendOneRatePermitTwice(bool rollover)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var clock = new AdmissionReentryClock();
        await using var node = SharpLinkNode.CreateBuilder().Gateway("api").AllowAnonymous("api")
            .ConfigureRuntime(runtime => runtime.UseTimeProvider(clock)).Build();
        await using var service = await node.CreateServiceAsync<IJsonQuotaProbe>(new QuotaProbe(), Expose.On("api"), ct);
        await node.UpdateAdmissionAsync(new(4, 4, 4, 4, MaxCallsPerSecond: 1), cancellationToken: ct);
        await node.StartAsync(ct);
        var method = node.ResolveContract(typeof(IJsonQuotaProbe)).Contract.Methods.Single().MethodId;
        ValueTask<RpcServiceCall<IJsonQuotaProbe>> Acquire(string session)
            => service.AcquireGatewayAsync("api", method, new(session, null), ct);
        static bool RateLimited(SharpLinkException error) => error.Code == SharpLinkErrorCode.ResourceExhausted &&
            error.DetailCode == SharpLinkErrorDetails.ResourceExhausted.AdmissionRate;

        if (rollover)
        {
            await using var initial = await Acquire("initial");
            clock.Timestamp += clock.TimestampFrequency;
        }

        Task<RpcServiceCall<IJsonQuotaProbe>>? inner = null;
        clock.OnTimestamp = () =>
        {
            // On rollover the outer timestamp is already stale when its getter returns.
            if (rollover) clock.Timestamp += clock.TimestampFrequency;
            inner = Acquire("inner").AsTask();
        };
        var outer = Acquire("outer");
        await using var winner = await inner!;
        await ExpectAsync<SharpLinkException>(async () => { await using var extra = await outer; }, RateLimited);
        clock.Timestamp += clock.TimestampFrequency - 1;
        await ExpectAsync<SharpLinkException>(async () => { await using var early = await Acquire("early"); }, RateLimited);
        clock.Timestamp++;
        await using var next = await Acquire("next");
        Check(node.AdmissionSnapshot.Active == 2 && node.AdmissionRejections.Rate == 2,
            "The nested winner must hold its permit for exactly one full window.");
    }

    [Test]
    public async Task ClockWithdrawalCannotAdmitARetiredGenerationOrSpendItsPermit()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var clock = new AdmissionReentryClock();
        await using var node = SharpLinkNode.CreateBuilder().Gateway("api").AllowAnonymous("api")
            .ConfigureRuntime(runtime => runtime.UseTimeProvider(clock)).Build();
        var exposure = Expose.On("api");
        await using var other = await node.CreateServiceAsync<INodeV5Counter>(new Counter(1), exposure, ct);
        await node.UpdateAdmissionAsync(new(4, 4, 4, 4, MaxCallsPerSecond: 3), cancellationToken: ct);
        await node.StartAsync(ct);
        var method = node.ResolveContract(typeof(IJsonQuotaProbe)).Contract.Methods.Single().MethodId;
        var context = new SharpLinkCallContextSnapshot("session",
            new SharpLinkAuthenticationContext("subject", expiresAt: DateTimeOffset.MaxValue));

        foreach (var duringExpiryCheck in new[] { false, true })
        {
            await using var service = await node.CreateServiceAsync<IJsonQuotaProbe>(new QuotaProbe(), exposure, ct);
            await using var held = await service.AcquireGatewayAsync("api", method, context, ct);
            async Task<Retirement> WithdrawAsync()
            {
                var retirement = (await service.RemoveServiceAsync(cancellationToken: ct)).Retirement;
                Check(!await retirement.DrainAsync(TimeSpan.Zero, ct), "Drain passed the held lease.");
                return retirement;
            }

            Task<Retirement>? withdrawal = null;
            void Withdraw() => withdrawal = WithdrawAsync();
            if (duringExpiryCheck) clock.OnUtcNow = Withdraw;
            else clock.OnTimestamp = Withdraw;
            await ExpectAsync<SharpLinkException>(async () =>
            {
                await using var stale = await service.AcquireGatewayAsync("api", method, context, ct);
            }, e => e.Code == SharpLinkErrorCode.RouteRetired);
            var retired = await withdrawal!.WaitAsync(ct);
            Check(retired.RemainingCalls == 1 && node.AdmissionSnapshot is { Active: 1, IdentityPartitions: 1 },
                "Withdrawal changed the live lease count.");
            await held.DisposeAsync();
            await retired.WaitAsync(ct);
        }

        // The third permit is still available. Withdrawing another contract
        // during its acquisition must not invalidate this service.
        await using var current = await node.CreateServiceAsync<IJsonQuotaProbe>(new QuotaProbe(), exposure, ct);
        Task<ChangeReceipt>? unrelated = null;
        clock.OnTimestamp = () => unrelated = other.RemoveServiceAsync(cancellationToken: ct).AsTask();
        await using var last = await current.AcquireGatewayAsync("api", method, context, ct);
        await (await unrelated!.WaitAsync(ct)).Retirement.WaitAsync(ct);
        Check(node.AdmissionSnapshot.Active == 1 && node.AdmissionRejections.Rate == 0,
            "Stale admissions consumed capacity or an unrelated change invalidated the route.");
    }

    [Test]
    public async Task QueuedIdentityKeepsTheLastPartitionWhenActiveCallsReachZero()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var clock = new AdmissionReentryClock();
        await using var node = SharpLinkNode.CreateBuilder().Gateway("api").AllowAnonymous("api")
            .ConfigureRuntime(runtime => runtime.UseTimeProvider(clock)).Build();
        await using var service = await node.CreateServiceAsync<IJsonQuotaProbe>(new QuotaProbe(), Expose.On("api"), ct);
        await node.UpdateAdmissionAsync(new(4, 4, 4, 1, MaxQueue: 1, MaxActiveIdentities: 1), cancellationToken: ct);
        await node.StartAsync(ct);
        var method = node.ResolveContract(typeof(IJsonQuotaProbe)).Contract.Methods.Single().MethodId;

        ValueTask<RpcServiceCall<IJsonQuotaProbe>> Acquire(string session, string tenant)
            => service.AcquireGatewayAsync("api", method, new(session, new SharpLinkAuthenticationContext("user", tenant)), ct);

        await using var owner = await Acquire("owner", "north");
        var waiting = UseAsync("waiting", "north");
        Check(node.AdmissionSnapshot is { Active: 1, Queued: 1, IdentityPartitions: 1 },
            "The second north session did not fill the queue.");

        // Return north's only lease during south's rate check. Pause the
        // awakened waiter at its own rate check until south is rejected.
        using var resume = new ManualResetEventSlim();
        Task? returned = null;
        clock.OnTimestamp = () =>
        {
            clock.OnTimestamp = () => resume.Wait(ct);
            returned = owner.DisposeAsync().AsTask();
            Check(node.AdmissionSnapshot is { Active: 0, Queued: 1, IdentityPartitions: 1 },
                "The queued identity lost its partition between leases.");
        };
        try
        {
            await ExpectAsync<SharpLinkException>(() => UseAsync("other", "south"),
                error => error.Code == SharpLinkErrorCode.ResourceExhausted &&
                    error.DetailCode == SharpLinkErrorDetails.ResourceExhausted.AdmissionQueue);
        }
        finally { resume.Set(); }
        await returned!.WaitAsync(ct);
        await waiting.WaitAsync(ct);
        Check(node.AdmissionSnapshot == default && node.AdmissionRejections.Queue == 1,
            "The original waiter did not reclaim and release the partition after one queue rejection.");

        async Task UseAsync(string session, string tenant)
        {
            await using var lease = await Acquire(session, tenant);
        }
    }

    [Test]
    public async Task OverlappingIdentitiesAndSessionCloseKeepTheLastPhysicalLease()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        await using var node = SharpLinkNode.CreateBuilder().Gateway("api").AllowAnonymous("api").Build();
        var exposure = Expose.On("api").RequireMethodScope(nameof(IJsonQuotaProbe.Hold), "hold");
        await using var service = await node.CreateServiceAsync<IJsonQuotaProbe>(new QuotaProbe(), exposure, ct);
        await node.UpdateAdmissionAsync(new(8, 8, 8, 2, MaxActiveIdentities: 2), cancellationToken: ct);
        await node.StartAsync(ct);
        var method = node.ResolveContract(typeof(IJsonQuotaProbe)).Contract.Methods.Single().MethodId;

        ValueTask<RpcServiceCall<IJsonQuotaProbe>> Acquire(string session, string tenant)
            => service.AcquireGatewayAsync("api", method, new(session, new SharpLinkAuthenticationContext("same", tenant, ["hold"])), ct);

        await using var first = await Acquire("a", "north");
        await using var second = await Acquire("b", "south");
        await first.DisposeAsync();
        // Revisit the second partition while the first slot is free.
        await using var repeated = await Acquire("b", "south");
        Check(node.AdmissionSnapshot is { Active: 2, IdentityPartitions: 1 }, "A live tenant split into two partitions.");
        await ExpectAsync<SharpLinkException>(async () => { await using var extra = await Acquire("c", "south"); },
            e => e.Code == SharpLinkErrorCode.ResourceExhausted);
        await using var replacement = await Acquire("c", "east");
        Check(node.AdmissionSnapshot is { Active: 3, IdentityPartitions: 2 } && node.AdmissionRejections.Identity == 1,
            "The returning tenant's quota leaked into a new partition.");

        // The old calls entered with spare capacity. Replacement must keep
        // their charges, including after tightening below the live count.
        var next = new QuotaProbe();
        var retired = (await service.ReplaceServiceAsync(next, cancellationToken: ct)).Retirement;
        await node.UpdateAdmissionAsync(new(8, 8, 8, 4, MaxActiveIdentities: 1), cancellationToken: ct);
        await ExpectAsync<SharpLinkException>(async () => { await using var extra = await Acquire("d", "west"); },
            e => e.Code == SharpLinkErrorCode.ResourceExhausted);
        await ExpectAsync<SharpLinkException>(async () =>
        {
            await using var denied = await service.AcquireGatewayAsync("api", method,
                new("c", new SharpLinkAuthenticationContext("same", "east")), ct);
        }, e => e.Code == SharpLinkErrorCode.AuthorizationDenied);
        await using var active = await Acquire("d", "east");
        Check(ReferenceEquals(active.Instance, next) && retired.RemainingCalls == 3 &&
            node.AdmissionSnapshot is { Active: 4, IdentityPartitions: 2 } && node.AdmissionRejections.Partition == 1,
            "Replacement lost a charge, bypassed a scope or blocked an existing partition.");
        await active.DisposeAsync();

        var close = node.CloseSessionAsync("b").AsTask();
        await repeated.DisposeAsync();
        Check(!close.IsCompleted, "Session cleanup passed a live call.");
        await second.DisposeAsync();
        await close.WaitAsync(ct);
        Check(node.AdmissionSnapshot is { Active: 1, IdentityPartitions: 1 }, "Session cleanup released the wrong partition.");
        Check(retired.RemainingCalls == 1 && !retired.ReferencesReleased, "A new generation released an old lease.");
        await replacement.DisposeAsync();
        await retired.WaitAsync(ct);
        Check(node.AdmissionSnapshot is { Active: 0, IdentityPartitions: 0 }, "Physical return retained an idle partition.");
    }
}
