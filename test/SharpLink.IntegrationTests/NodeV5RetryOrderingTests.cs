using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    private sealed class RetryParentProbe : IPeerRetryProbe
    {
        internal int Executions;
        public ValueTask<int> ReadAsync(int failures, CancellationToken ct,
            SharpLinkParentDeadline parent = default, SharpLinkCallContextValue call = default)
            => ValueTask.FromResult(Interlocked.Increment(ref Executions));
        public ValueTask<int> WriteAsync(CancellationToken ct) => throw new NotSupportedException();
        public IAsyncEnumerable<int> WatchAsync(CancellationToken ct) => throw new NotSupportedException();
        public ValueTask NotifyAsync() => throw new NotSupportedException();
    }

    [Test, NotInParallel, MatrixDataSource]
    public async Task RetryDecisionOrdersCancellationAgainstTheLogicalCutoff(
        [Matrix("local-payload", "late-timer", "foreign-parent")] string scenario,
        [Matrix(false, true)] bool expiredFirst)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        using var caller = new CancellationTokenSource();
        var local = new ManualTimeProvider();
        var source = new ManualTimeProvider();
        var cutoff = TimeSpan.FromMilliseconds(100);
        bool unsent = scenario == "local-payload";
        bool projected = scenario == "foreign-parent";
        var pipe = "n5-retry-order-" + Guid.NewGuid().ToString("N");
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("in", pipe).AllowAnonymous("in")
            .UseLimits(unsent ? new NodeLimits { MaxPayloadBytes = 256 } : new NodeLimits())
            .ConfigureRuntime(b => b.UseTimeProvider(local)).Build();
        var handler = new ObservedRead { Callback = new Counter(0) };
        var probe = new RetryParentProbe();
        await using var service = await server.CreateServiceAsync<IObservedRead>(handler, Expose.On("in"), ct);
        await using var child = await server.CreateServiceAsync<IPeerRetryProbe>(probe, Expose.On("in"), ct);
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("out", pipe).AllowAnonymous("out")
            .UseLimits(new() { CallTimeout = projected ? TimeSpan.FromSeconds(1) : cutoff, MaxIdempotentAttempts = 2 })
            .ConfigureRuntime(b => b.UseTimeProvider(local)).Build();
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        if (!unsent)
            await server.UpdateAdmissionAsync(new(8, 8, 8, 8, MaxCallsPerSecond: 1), cancellationToken: ct);
        await using var session = await client.OpenSessionAsync("out", ct);
        var proxy = session.GetProxy<IObservedRead>();
        var nested = session.GetProxy<IPeerRetryProbe>();
        if (projected) await nested.ReadAsync(0, ct);
        else if (!unsent) await proxy.Load(ct);

        // Both orders end at 101 ms. The foreign source stays frozen so only
        // the projection can expire. A late timer never runs during observation.
        var parent = new SharpLinkParentDeadline(RpcDeadline.Create(cutoff, source), source);
        void Advance(int milliseconds)
        {
            var elapsed = TimeSpan.FromMilliseconds(milliseconds);
            if (scenario == "late-timer") local.AdvanceWithoutRunningTimers(elapsed);
            else local.Advance(elapsed);
        }

        using var samples = new FailureSamples(activity =>
        {
            if (activity.OperationName != "rpc.attempt" || caller.IsCancellationRequested) return;
            Advance(expiredFirst ? 101 : 91);
            caller.Cancel();
            if (!expiredFirst) Advance(10);
        });
        Task Invoke() => unsent ? proxy.Read(new byte[1024], caller.Token).AsTask().WaitAsync(ct)
            : projected ? nested.ReadAsync(0, caller.Token, parent).AsTask().WaitAsync(ct)
            : proxy.Load(caller.Token).AsTask().WaitAsync(ct);

        if (expiredFirst)
            await ExpectAsync<SharpLinkException>(Invoke, error => error.Code == SharpLinkErrorCode.DeadlineExceeded);
        else
            await ExpectAsync<OperationCanceledException>(Invoke, error => error.CancellationToken == caller.Token);
        Check(caller.IsCancellationRequested && local.GetTimestamp() == TimeSpan.FromMilliseconds(101).Ticks &&
            source.GetTimestamp() == 0, "The observer did not cross the intended cutoff.");
        Check(handler.Executions + probe.Executions == (unsent ? 0 : 1) &&
            server.AdmissionRejections.Rate == (unsent ? 0 : 1) && session.IsActive,
            "A rejected call reached the handler, replayed or closed the session.");
        if (unsent)
            CheckFailureEvent(samples.Attempts.Single(), SharpLinkErrorCode.ResourceExhausted,
                "Encode", "framework", false, submitted: false);
        else
            CheckFailureEvent(samples.Attempts.Single(), SharpLinkErrorCode.ResourceExhausted,
                "Admission", "remote", false, SharpLinkErrorDetails.ResourceExhausted.AdmissionRate);
        CheckFailureEvent(samples.Calls.Single(),
            expiredFirst ? SharpLinkErrorCode.DeadlineExceeded : SharpLinkErrorCode.Cancelled,
            "Backoff", expiredFirst ? "deadline" : "caller", false, submitted: !unsent);
    }
}
