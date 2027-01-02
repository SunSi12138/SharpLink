namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    private sealed class WaitSetupClock : TimeProvider
    {
        internal readonly TimeoutException Failure = new("Timer factory failed.");
        internal bool Armed;
        internal int Attempts;
        internal long Now;
        public override long GetTimestamp() => Now;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (!Armed) return base.CreateTimer(callback, state, dueTime, period);
            if (++Attempts == 1) throw Failure;
            // Bound a regression even when the injected clock never advances.
            throw new InvalidOperationException("The failed timer was retried as an expired rate window.");
        }
    }

    [Test]
    public async Task AFailedRateTimerMustReleaseItsQueueEntryWithoutRetrying()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var clock = new WaitSetupClock();
        await using var node = SharpLinkNode.CreateBuilder().Gateway("api").AllowAnonymous("api")
            .ConfigureRuntime(runtime => runtime.UseTimeProvider(clock)).Build();
        await using var service = await node.CreateServiceAsync<IJsonQuotaProbe>(new QuotaProbe(), Expose.On("api"), ct);
        await node.UpdateAdmissionAsync(new(1, 1, 1, 1, MaxQueue: 1, MaxCallsPerSecond: 1), cancellationToken: ct);
        await node.StartAsync(ct);
        var method = node.ResolveContract(typeof(IJsonQuotaProbe)).Contract.Methods.Single().MethodId;
        await TakeAsync();
        clock.Armed = true;
        try { await ExpectAsync<TimeoutException>(TakeAsync, e => ReferenceEquals(e, clock.Failure)); }
        finally { clock.Armed = false; }
        Check(clock.Attempts == 1 && node.AdmissionSnapshot == default, "The failed admission retried or leaked its queue slot.");
        clock.Now += clock.TimestampFrequency;
        await TakeAsync();
        Check(node.AdmissionSnapshot == default, "Admission did not recover after the failed timer.");

        async Task TakeAsync()
        {
            await using var lease = await service.AcquireGatewayAsync("api", method, new("client", null), ct);
        }
    }

    [Test]
    public async Task AFailedRetirementTimerDoesNotCancelTheRetiredHandler()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var clock = new WaitSetupClock();
        await using var node = SharpLinkNode.CreateBuilder().Gateway("api").AllowAnonymous("api")
            .ConfigureRuntime(runtime => runtime.UseTimeProvider(clock)).Build();
        await using var service = await node.CreateServiceAsync<IJsonQuotaProbe>(new QuotaProbe(), Expose.On("api"), ct);
        await node.StartAsync(ct);
        var method = node.ResolveContract(typeof(IJsonQuotaProbe)).Contract.Methods.Single().MethodId;
        using var handler = new DeadlineCancellation(Timeout.InfiniteTimeSpan, clock, ct);
        await using var held = await service.AcquireGatewayAsync("api", method, new("client", null), ct, cancellation: handler);
        var retired = (await service.ReplaceServiceAsync(new QuotaProbe(), cancellationToken: ct)).Retirement;
        clock.Armed = true;
        try
        {
            await ExpectAsync<TimeoutException>(() => retired.DrainAsync(TimeSpan.FromSeconds(5), ct),
                e => ReferenceEquals(e, clock.Failure));
        }
        finally { clock.Armed = false; }
        Check(clock.Attempts == 1 && !handler.IsSignalled && retired.RemainingCalls == 1 && !retired.ReferencesReleased,
            "A timer setup fault was mistaken for elapsed grace.");
        Check(!await retired.DrainAsync(TimeSpan.Zero, ct) && handler.StoppedByOwner && retired.RemainingCalls == 1,
            "A later genuine grace expiry did not signal the handler.");
        await held.DisposeAsync();
        await retired.WaitAsync(ct);
        Check(retired.RemainingCalls == 0 && retired.ReferencesReleased, "The retired handler did not drain.");
    }
}
