namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    private sealed class TargetExpiryFailureClock : TimeProvider
    {
        internal readonly TimeoutException Failure = new("Expiry monitor could not start.");
        internal int Attempts;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime != TimeSpan.FromDays(1)) return base.CreateTimer(callback, state, dueTime, period);
            Interlocked.Increment(ref Attempts);
            throw Failure;
        }
    }

    [Test, MatrixDataSource]
    public async Task TargetExpirySetupFailureDoesNotReplaceOrPoisonTheCurrentSnapshot(
        [Matrix(false, true)] bool empty, [Matrix(false, true)] bool useTry)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var clock = new TargetExpiryFailureClock();
        var dial = new FrozenTargetDialer();
        await using var node = SharpLinkNode.CreateBuilder().ConfigureRuntime(b => b.UseTimeProvider(clock))
            .Dial("wait", () => dial).AllowAnonymous("wait").Build();
        await node.StartAsync(ct);
        await using var target = await node.CreateTargetAsync("owner", new([]), ct);
        var original = target.Current;
        var stamp = target.RevisionStamp;
        var timeout = Timeout.InfiniteTimeSpan;

        ValueTask<NodeTargetResolution> Resolve(CancellationToken _)
            => new(new NodeTargetResolution(42, new(empty ? [] : ["wait"]), clock.GetUtcNow().AddDays(1)));

        Task pending = useTry ? target.TryRefreshAsync(Resolve, timeout, stamp, caller.Token).AsTask()
            : target.RefreshAsync(Resolve, timeout, stamp, caller.Token).AsTask();
        try
        {
            await Task.WhenAny(pending, dial.Started.Task).WaitAsync(ct);
            Check(!dial.Started.Task.IsCompleted, "A failed expiry monitor still started a dial.");
            await ExpectAsync<TimeoutException>(() => pending, error => ReferenceEquals(error, clock.Failure));
            Check(clock.Attempts == 1 && target.RevisionStamp == stamp &&
                target.Current == original && target.SourceRevision == -1,
                "A failed expiry monitor committed a candidate or consumed a revision.");
        }
        finally
        {
            dial.Return.TrySetResult();
            await caller.CancelAsync();
            await pending.WaitAsync(ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        var replacement = await target.ReplaceAsync(new([]), timeout, stamp, ct);
        CheckTargetReceipt(node, replacement, stamp with { Revision = 2 });
        await replacement.Retirement.WaitAsync(ct);
        Check(dial.Count == 0, "A dial outlived expiry initialization.");
    }
}
