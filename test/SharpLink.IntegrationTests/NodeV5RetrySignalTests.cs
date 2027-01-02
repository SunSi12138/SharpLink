using System.IO.Pipelines;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    private sealed class RetryDisposalClock : TimeProvider
    {
        internal readonly ManualTimeProvider Local = new();
        internal Action? OnAttemptDisposal;
        public override long TimestampFrequency => Local.TimestampFrequency;
        public override long GetTimestamp() => Local.GetTimestamp();
        public override DateTimeOffset GetUtcNow() => Local.GetUtcNow();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = Local.CreateTimer(callback, state, dueTime, period);
            return state is DeadlineCancellation && Activity.Current?.OperationName == "rpc.attempt" &&
                Interlocked.Exchange(ref OnAttemptDisposal, null) is { } dispose
                ? new AttemptTimer(timer, dispose) : timer;
        }

        private sealed class AttemptTimer(ITimer timer, Action dispose) : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => timer.Change(dueTime, period);
            public ValueTask DisposeAsync() { Dispose(); return default; }
            public void Dispose()
            {
                timer.Dispose();
                dispose();
            }
        }
    }

    private static void CrossRetryCutoff(ManualTimeProvider clock, CancellationTokenSource caller, bool expiredFirst)
    {
        // Do not dispatch timers. A delayed callback cannot establish when the
        // monotonic deadline was reached relative to the caller's cancellation.
        clock.AdvanceWithoutRunningTimers(TimeSpan.FromMilliseconds(expiredFirst ? 101 : 91));
        caller.Cancel();
        if (!expiredFirst) clock.AdvanceWithoutRunningTimers(TimeSpan.FromMilliseconds(10));
    }

    private static async Task CheckRetrySignalsAsync(Task<int> pending, FailureSamples samples, bool expiredFirst,
        bool submitted, CancellationToken caller, CancellationToken guard)
    {
        if (expiredFirst)
            await ExpectAsync<SharpLinkException>(() => pending.WaitAsync(guard),
                error => error.Code == SharpLinkErrorCode.DeadlineExceeded);
        else
            await ExpectAsync<OperationCanceledException>(() => pending.WaitAsync(guard),
                error => error.CancellationToken == caller);
        Check(caller.IsCancellationRequested && !guard.IsCancellationRequested,
            "The original caller did not cancel within the test guard.");
        if (submitted)
            CheckFailureEvent(samples.Attempts.Single(), SharpLinkErrorCode.ResourceExhausted,
                "Admission", "remote", false, SharpLinkErrorDetails.ResourceExhausted.AdmissionRate);
        else
            CheckFailureEvent(samples.Attempts.Single(), SharpLinkErrorCode.ResourceExhausted,
                "Queue", "framework", false, SharpLinkErrorDetails.ResourceExhausted.SendQueueCapacity, submitted: false);
        CheckFailureEvent(samples.Calls.Single(),
            expiredFirst ? SharpLinkErrorCode.DeadlineExceeded : SharpLinkErrorCode.Cancelled,
            "Backoff", expiredFirst ? "deadline" : "caller", false, submitted: submitted);
    }

    [Test, NotInParallel, MatrixDataSource]
    public async Task RetryDecisionObservesCancellationDuringAttemptDisposalOrParentExpiry(
        [Matrix("dispose", "parent-source")] string phase, [Matrix(false, true)] bool expiredFirst)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        using var caller = new CancellationTokenSource();
        var clock = new RetryDisposalClock();
        var source = new ManualTimeProvider();
        bool foreign = phase == "parent-source";
        var cutoff = TimeSpan.FromMilliseconds(100);
        var requests = new Pipe();
        var replies = new Pipe();
        await using var remote = new DrainPipe(replies, requests);
        await using var node = SharpLinkNode.CreateBuilder()
            .UseLimits(new() { CallTimeout = foreign ? TimeSpan.FromSeconds(1) : cutoff, MaxIdempotentAttempts = 2 })
            .ConfigureRuntime(b => b.UseTimeProvider(clock))
            .Dial("wire", () => new DrainPipeFactory(new DrainPipe(requests, replies))).AllowAnonymous("wire").Build();
        var wire = new WirePeer(remote, ct);
        await using var peer = await OpenBudgetPeerAsync(node, wire, ct);
        var proxy = peer.CreateProxy<IPeerRetryProbe>();
        var preparing = proxy.PrepareAsync(TimeSpan.FromSeconds(5), ct).AsTask();
        await wire.GrantAsync(0, 1, node.ResolveContract(typeof(IPeerRetryProbe)).Contract, 0x1000001);
        await preparing.WaitAsync(ct);

        var parent = foreign ? new SharpLinkParentDeadline(RpcDeadline.Create(cutoff, source), source) : default;
        int signals = 0;
        void Cross()
        {
            if (Interlocked.Increment(ref signals) == 1)
                CrossRetryCutoff(foreign ? source : clock.Local, caller, expiredFirst);
        }

        using (var samples = new FailureSamples(activity =>
        {
            if (foreign && activity.OperationName == "rpc.attempt") Cross();
        }))
        {
            if (!foreign) clock.OnAttemptDisposal = Cross;
            var pending = proxy.Service.ReadAsync(42, caller.Token, parent).AsTask();
            var request = await wire.ReadAsync(4, 0, 1);
            var route = request.Long();
            Check(request.Long() == cutoff.Ticks, "The request carried the wrong deadline.");
            // The Pong proves the request flush has settled. Disposal now runs
            // on the retry path before it can make a backoff decision.
            await wire.WriteAsync(14, 1, 1, [42]);
            (await wire.ReadAsync(15, 1, 1)).End([42]);
            await wire.WriteAsync(5, 0, 1, [9, 0, 0, 0, 5, 0, 0, 0, 1]);
            await CheckRetrySignalsAsync(pending, samples, expiredFirst, true, caller.Token, ct);
            var end = TimeSpan.FromMilliseconds(101).Ticks;
            Check(signals == 1 && clock.GetTimestamp() == (foreign ? 0 : end) &&
                source.GetTimestamp() == (foreign ? end : 0), "The wrong clock advanced or the signal ran twice.");
            Check(!clock.Local.HasActiveTimerAt(cutoff.Ticks), "The attempt deadline was retained.");

            // A different argument and a fresh budget identify the next request.
            var fresh = proxy.Service.ReadAsync(17, ct).AsTask();
            var second = await wire.ReadAsync(4, 0, 2);
            Check(second.Long() == route && second.Long() == node.Limits.CallTimeout.Ticks && second.Short() == 0,
                "The next request did not start with a fresh budget.");
            second.End(I32(17));
            await wire.WriteAsync(5, 0, 2, [.. new byte[8], .. I32(17)]);
            Check(await fresh.WaitAsync(ct) == 17, "A retry consumed the fresh request ID.");
        }
    }

    [Test, NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public async Task WaitingRetryOrdersCancellationAgainstAnOverdueDeadlineTimer(bool expiredFirst)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        using var caller = new CancellationTokenSource();
        var clock = new ManualTimeProvider();
        var cutoff = TimeSpan.FromMilliseconds(100);
        var requests = new Pipe();
        var replies = new Pipe();
        await using var remote = new DrainPipe(replies, requests);
        await using var node = SharpLinkNode.CreateBuilder()
            .UseLimits(new()
            {
                SendBytes = 1024,
                ControlReserve = 64,
                ResponseReserve = 64,
                CallTimeout = cutoff,
                MaxIdempotentAttempts = 2
            })
            .ConfigureRuntime(b => b.UseTimeProvider(clock))
            .Dial("wire", () => new DrainPipeFactory(new DrainPipe(requests, replies))).AllowAnonymous("wire").Build();
        var wire = new WirePeer(remote, ct);
        await using var peer = await OpenBudgetPeerAsync(node, wire, ct);
        var proxy = peer.CreateProxy<IObservedRead>();
        var contract = node.ResolveContract(typeof(IObservedRead)).Contract;
        var preparing = proxy.PrepareAsync(TimeSpan.FromSeconds(5), ct).AsTask();
        await wire.GrantAsync(0, 1, contract, 0x1000001);
        await preparing.WaitAsync(ct);

        // The prepared session refuses this frame synchronously. Both timer
        // factories have returned by the time the retry suspends the caller.
        using (var samples = new FailureSamples())
        {
            var pending = proxy.Service.Read(new byte[1024], caller.Token).AsTask();
            var retry = TimeSpan.FromMilliseconds(10).Ticks;
            Check(!pending.IsCompleted && samples.Attempts.Length == 1 && samples.Calls.Length == 0 &&
                clock.HasActiveTimerAt(retry) && clock.HasActiveTimerAt(cutoff.Ticks),
                "The retry did not suspend with both timers armed.");
            CrossRetryCutoff(clock, caller, expiredFirst);
            await CheckRetrySignalsAsync(pending, samples, expiredFirst, false, caller.Token, ct);
            Check(clock.GetTimestamp() == TimeSpan.FromMilliseconds(101).Ticks &&
                !clock.HasActiveTimerAt(retry) && !clock.HasActiveTimerAt(cutoff.Ticks),
                "The delayed retry or deadline timer survived cancellation.");
        }

        // Neither the oversize frame nor a retry can claim the first wire ID.
        var fresh = proxy.Service.Read([42], ct).AsTask();
        var first = await wire.ReadAsync(4, 0, 1);
        first.Request(0x1000001 + contract.Methods.TakeWhile(m => m.Name != nameof(IObservedRead.Read)).Count());
        await wire.WriteAsync(5, 0, 1, [.. new byte[8], .. I32(42)]);
        Check(await fresh.WaitAsync(ct) == 42, "A retry displaced the first submitted call.");
    }
}
