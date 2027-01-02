using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    public async Task TargetChangeResultsShareReceiptsAndProtectThePublishedRevision()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var timeout = Timeout.InfiniteTimeSpan;
        await using var node = SharpLinkNode.CreateBuilder().Build();
        var early = await node.TryCreateTargetAsync("target", new([]), ct);
        Check(early.Code == RpcChangeCode.InvalidState && !early.Succeeded, "An unstarted node accepted a target.");
        await node.StartAsync(ct);
        var created = await node.TryCreateTargetAsync("target", new([]), ct);
        await using var target = created.Value!;
        var duplicate = await node.TryCreateTargetAsync("target", new([]), ct);
        Check(created.Succeeded && duplicate.Code == RpcChangeCode.AlreadyExists &&
            node.GetTarget("target") == target, "A duplicate creation replaced the registered target.");

        var replaced = await target.TryReplaceAsync(new([]), timeout, 1, ct);
        var stale = await target.TryReplaceAsync(new([]), timeout, 1, ct);
        Check(replaced.Succeeded && replaced.Value!.Revision == 2 && stale.Code == RpcChangeCode.Conflict &&
            target.Revision == 2, "A stale replacement rewrote a published target.");
        ValueTask<NodeTargetResolution> Resolve(CancellationToken _) => new(new NodeTargetResolution(12, new([])));
        var refreshed = await target.TryRefreshAsync(Resolve, timeout, ct);
        var ignored = await target.TryRefreshAsync(Resolve, timeout, ct);
        Check(refreshed.Succeeded && refreshed.Value!.Revision == 3 && ignored.Code == RpcChangeCode.Conflict &&
            await target.RefreshAsync(Resolve, timeout, ct) == null && target.Revision == 3,
            "A duplicate resolver result changed the publication.");
        var conflict = await target.TryRemoveAsync(2, ct);
        var removed = await target.TryRemoveAsync(3, ct);
        var repeated = await target.TryRemoveAsync(cancellationToken: ct);
        Check(conflict.Code == RpcChangeCode.Conflict && removed.Succeeded && removed.Value!.Revision == 4 &&
            repeated.Value == removed.Value && !node.TryGetTarget("target", out _), "Unexpected removal receipt.");
        foreach (var receipt in new[] { replaced.Value!, refreshed.Value!, removed.Value! })
        {
            Check(receipt.RegistrationId == target.RegistrationId && receipt.PublisherEpoch == node.PublisherEpoch &&
                node.GetChange(receipt.OperationId) == receipt, "Target change history lost the published receipt.");
            await receipt.Retirement.WaitAsync(ct);
        }
    }

    [Test]
    public async Task TargetChangeResultsPreserveCancellationArgumentsAndResolverFailures()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var cancelled = new CancellationToken(true);
        var timeout = Timeout.InfiniteTimeSpan;
        await using var node = SharpLinkNode.CreateBuilder().Build();
        await node.StartAsync(ct);
        await using var target = await node.CreateTargetAsync("target", new([]), ct);
        await ExpectAsync<OperationCanceledException>(() => node.TryCreateTargetAsync("other", new([]), cancelled).AsTask(),
            e => e.CancellationToken == cancelled);
        await ExpectAsync<OperationCanceledException>(() => target.TryReplaceAsync(new([]), timeout, 1, cancelled).AsTask(),
            e => e.CancellationToken == cancelled);
        await ExpectAsync<OperationCanceledException>(() => target.TryRefreshAsync(_ => throw new InvalidOperationException(),
            timeout, cancelled).AsTask(), e => e.CancellationToken == cancelled);
        await ExpectAsync<OperationCanceledException>(() => target.TryRemoveAsync(1, cancelled).AsTask(),
            e => e.CancellationToken == cancelled);
        await ExpectAsync<ArgumentException>(() => target.TryReplaceAsync(new(["unknown"]), timeout, 1, ct).AsTask(), _ => true);
        Exception[] failures =
        [
            new IOException("Resolver failed."),
            new TimeoutException("Resolver timed out."),
            new SharpLinkException(SharpLinkErrorCode.Unavailable, "Resolver is unavailable."),
            new RpcChangeException(RpcChangeCode.Conflict, "Resolver reported a conflict.")
        ];
        foreach (var failure in failures)
        {
            await ExpectAsync<Exception>(() => target.RefreshAsync(_ => ValueTask.FromException<NodeTargetResolution>(failure),
                timeout, ct).AsTask(), e => ReferenceEquals(e, failure));
            await ExpectAsync<Exception>(() => target.TryRefreshAsync(_ => ValueTask.FromException<NodeTargetResolution>(failure),
                timeout, ct).AsTask(), e => ReferenceEquals(e, failure));
        }
        Check(!node.TryGetTarget("other", out _) && node.GetTarget("target") == target && target.Revision == 1,
            "A failed or cancelled change altered the target registry.");
    }

    [Test]
    public async Task TargetChangeResultsDistinguishPreparationTimeoutAndWarmupCapacity()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var clock = new ManualTimeProvider();
        var dial = new FrozenTargetDialer();
        await using var node = SharpLinkNode.CreateBuilder().ConfigureRuntime(b => b.UseTimeProvider(clock))
            .UseLimits(new() { MaxTargetSurgeSessions = 0 }).Dial("wait", () => dial).AllowAnonymous("wait").Build();
        await node.StartAsync(ct);
        await using var target = await node.CreateTargetAsync("target", new([]), ct);
        var timeout = TimeSpan.FromSeconds(1);
        var options = new NodeTargetOptions(["wait"]);
        try
        {
            var pending = target.TryReplaceAsync(options, timeout, 1, ct).AsTask();
            await dial.Started.Task.WaitAsync(ct);
            clock.Advance(timeout);
            var expired = await pending.WaitAsync(ct);
            await dial.Cancelled.Task.WaitAsync(ct);
            // The timed-out dial still holds the only physical slot.
            var blocked = await target.TryReplaceAsync(options, timeout, 1, ct);
            var refresh = await target.TryRefreshAsync(_ => ValueTask.FromResult(new NodeTargetResolution(4, options)), timeout, ct);
            await ExpectAsync<RpcChangeException>(() => target.ReplaceAsync(options, timeout, 1, ct).AsTask(),
                e => e.Code == RpcChangeCode.Unavailable);
            await ExpectAsync<RpcChangeException>(() => target.RefreshAsync(
                _ => ValueTask.FromResult(new NodeTargetResolution(4, options)), timeout, ct).AsTask(),
                e => e.Code == RpcChangeCode.Unavailable);
            Check(expired.Code == RpcChangeCode.DeadlineExceeded && blocked.Code == RpcChangeCode.Unavailable &&
                refresh.Code == RpcChangeCode.Unavailable && dial.Count == 1 && target.Revision == 1,
                "Warm-up refusal or timeout changed the published pool.");
        }
        finally { dial.Return.TrySetResult(); }
    }

    private sealed class ReentrantEndpointList(Action onCopy) : IReadOnlyList<string>
    {
        public int Count => 1;
        public string this[int index] => index == 0 ? "wait" : throw new ArgumentOutOfRangeException(nameof(index));
        public IEnumerator<string> GetEnumerator()
        {
            onCopy();
            yield return this[0];
        }
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    [Test]
    [Arguments(false, "cancel")]
    [Arguments(true, "cancel")]
    [Arguments(false, "timeout")]
    [Arguments(true, "timeout")]
    [Arguments(false, "remove")]
    [Arguments(true, "remove")]
    public async Task TargetChangeRechecksBudgetAndRevisionAfterCopyingEndpoints(bool direct, string operation)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var clock = new ManualTimeProvider();
        var dial = new FrozenTargetDialer();
        await using var node = SharpLinkNode.CreateBuilder().ConfigureRuntime(b => b.UseTimeProvider(clock))
            .UseLimits(new() { MaxTargetSurgeSessions = 0 }).Dial("wait", () => dial).AllowAnonymous("wait").Build();
        await node.StartAsync(ct);
        await using var target = await node.CreateTargetAsync("target", new(["wait"]), ct);
        var original = target.Current;
        var timeout = TimeSpan.FromSeconds(1);
        Task<ChangeReceipt>? removal = null;
        try
        {
            await dial.Started.Task.WaitAsync(ct);
            // The original dial occupies the only slot. A stale attempt at
            // reservation would mask the rejection with Unavailable.
            var options = new NodeTargetOptions(new ReentrantEndpointList(() =>
            {
                if (operation == "cancel") caller.Cancel();
                else if (operation == "timeout") clock.Advance(timeout);
                else removal = target.RemoveAsync(1, ct).AsTask();
            }));
            if (operation == "cancel")
            {
                Task pending = direct ? target.ReplaceAsync(options, timeout, 1, caller.Token).AsTask()
                    : target.TryReplaceAsync(options, timeout, 1, caller.Token).AsTask();
                await ExpectAsync<OperationCanceledException>(() => pending.WaitAsync(ct), e => e.CancellationToken == caller.Token);
            }
            else
            {
                var expected = operation == "timeout" ? RpcChangeCode.DeadlineExceeded : RpcChangeCode.Conflict;
                if (direct)
                    await ExpectAsync<RpcChangeException>(() => target.ReplaceAsync(options, timeout, 1, ct).AsTask().WaitAsync(ct),
                        e => e.Code == expected);
                else
                {
                    var result = await target.TryReplaceAsync(options, timeout, 1, ct).AsTask().WaitAsync(ct);
                    Check(result.Code == expected && !result.Succeeded, "The capacity check masked the change rejection.");
                }
            }
            if (removal != null) await removal.WaitAsync(ct);
            Check(target.Revision == (operation == "remove" ? 2 : 1) && target.Current == original && dial.Count == 1,
                "A superseded change started a dial or published a candidate.");
        }
        finally { dial.Return.TrySetResult(); }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public Task DirectTargetChangesReportFrameworkDeadlinesAndRetainPhysicalTails(bool resolving)
        => CheckTargetDeadlineAsync(resolving, delayedSetup: false);

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public Task TargetChangeChargesTimerSetupToTheOriginalBudget(bool resolving)
        => CheckTargetDeadlineAsync(resolving, delayedSetup: true);

    private static async Task CheckTargetDeadlineAsync(bool resolving, bool delayedSetup)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var timeout = TimeSpan.FromSeconds(delayedSetup ? 5 : 1);
        var setup = delayedSetup ? new PreparationTimerClock(timeout) : null;
        var clock = setup?.Time ?? new ManualTimeProvider();
        var dial = new FrozenTargetDialer();
        await using var node = SharpLinkNode.CreateBuilder().ConfigureRuntime(b => b.UseTimeProvider((TimeProvider?)setup ?? clock))
            .Dial("wait", () => dial).AllowAnonymous("wait").Build();
        await node.StartAsync(ct);
        await using var target = await node.CreateTargetAsync("target", new([]), ct);
        var original = target.Current;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<NodeTargetResolution>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task pending = Task.CompletedTask;
        try
        {
            pending = resolving
                ? (Task)target.RefreshAsync(_ =>
                {
                    started.TrySetResult();
                    return new(release.Task);
                }, timeout, ct).AsTask()
                : target.ReplaceAsync(new(["wait"]), timeout, 1, ct).AsTask();
            Task ready = resolving ? started.Task : dial.Started.Task;
            await ready.WaitAsync(ct);
            if (delayedSetup)
            {
                Check(clock.GetTimestamp() == TimeSpan.TicksPerSecond, "Timer setup did not spend a second.");
                clock.Advance(TimeSpan.FromSeconds(4) - TimeSpan.FromTicks(1));
                Check(!pending.IsCompleted && clock.HasActiveTimerAt(timeout.Ticks),
                    "Timer registration shifted the target deadline.");
                clock.Advance(TimeSpan.FromTicks(1));
            }
            else clock.Advance(timeout);
            await ExpectAsync<RpcChangeException>(() => pending.WaitAsync(ct), e => e.Code == RpcChangeCode.DeadlineExceeded);
            Check(target.Revision == 1 && target.Current == original && dial.Count == (resolving ? 0 : 1),
                "A timed-out change altered the target.");
            var removed = await target.RemoveAsync(1, ct);
            Check(!removed.Retirement.WhenReleased.IsCompleted, "The late operation escaped physical retirement.");
            release.SetResult(new(4, new([])));
            dial.Return.TrySetResult();
            await removed.Retirement.WaitAsync(ct);
            Check(target.Revision == 2 && !node.TryGetTarget("target", out _), "The late operation republished the target.");
        }
        finally
        {
            dial.Return.TrySetResult();
            release.TrySetCanceled();
            await pending.WaitAsync(ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    [Test]
    public async Task TargetRefreshTimeoutKeepsLateResolverInTheRetirement()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var clock = new ManualTimeProvider();
        await using var node = SharpLinkNode.CreateBuilder().ConfigureRuntime(b => b.UseTimeProvider(clock)).Build();
        await node.StartAsync(ct);
        await using var target = await node.CreateTargetAsync("target", new([]), ct);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<NodeTargetResolution>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var timeout = TimeSpan.FromSeconds(1);
            var pending = target.TryRefreshAsync(_ =>
            {
                started.TrySetResult();
                return new(release.Task);
            }, timeout, ct).AsTask();
            await started.Task.WaitAsync(ct);
            clock.Advance(timeout);
            var result = await pending.WaitAsync(ct);
            var removed = await target.TryRemoveAsync(1, ct);
            Check(result.Code == RpcChangeCode.DeadlineExceeded && removed.Succeeded &&
                !removed.Value!.Retirement.WhenReleased.IsCompleted, "The resolver escaped physical retirement.");
            release.SetException(new RpcChangeException(RpcChangeCode.Conflict, "Late resolver failure."));
            await removed.Value!.Retirement.WaitAsync(ct);
        }
        finally { release.TrySetCanceled(); }
    }

    [Test]
    [Arguments("remove")]
    [Arguments("replace")]
    [Arguments("cancel")]
    public async Task TargetCommitRechecksOwnerRevisionAndCancellationAfterClockReturns(string operation)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var caller = new CancellationTokenSource();
        var ct = guard.Token;
        var clock = new AdmissionReentryClock();
        await using var node = SharpLinkNode.CreateBuilder().ConfigureRuntime(b => b.UseTimeProvider(clock)).Build();
        await node.StartAsync(ct);
        await using var target = await node.CreateTargetAsync("target", new([]), ct);
        var original = target.Current;
        Task<ChangeReceipt>? winner = null;
        // An empty candidate has no timer or dialer. Its first UTC read is
        // the expiry check at publication, after capturing the old revision.
        clock.OnUtcNow = () =>
        {
            Check(!NodeChangeGate(node).IsHeldByCurrentThread, "Target publication read the clock under the node gate.");
            if (operation == "cancel") caller.Cancel();
            else if (operation == "remove") winner = target.RemoveAsync(cancellationToken: ct).AsTask();
            else winner = target.ReplaceAsync(new([]), Timeout.InfiniteTimeSpan, cancellationToken: ct).AsTask();
        };
        var stale = target.ReplaceAsync(new([]), Timeout.InfiniteTimeSpan, cancellationToken: caller.Token).AsTask();
        if (operation == "cancel")
        {
            await ExpectAsync<OperationCanceledException>(() => stale.WaitAsync(ct), e => e.CancellationToken == caller.Token);
            Check(target.Revision == 1 && target.Current == original, "A cancelled candidate was published.");
            return;
        }

        await ExpectAsync<RpcChangeException>(() => stale.WaitAsync(ct), e => e.Code == RpcChangeCode.Conflict);
        var published = await winner!.WaitAsync(ct);
        await published.Retirement.WaitAsync(ct);
        Check(target.Revision == 2 && node.GetChange(published.OperationId) == published &&
            node.TryGetTarget(target.Name, out _) == (operation == "replace") &&
            (target.Current == original) == (operation == "remove"), "A stale candidate displaced the committed revision.");
    }

    [Test]
    public async Task TargetStatusReadsTheRevisionAfterClockReentry()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var clock = new AdmissionReentryClock();
        await using var node = SharpLinkNode.CreateBuilder().ConfigureRuntime(b => b.UseTimeProvider(clock)).Build();
        await node.StartAsync(ct);
        await using var target = await node.CreateTargetAsync("target", new([]), ct);
        Task<ChangeReceipt>? removal = null;
        clock.OnUtcNow = () => removal = target.RemoveAsync(cancellationToken: ct).AsTask();
        var status = target.Status;
        var receipt = await removal!.WaitAsync(ct);
        Check(status.Revision == receipt.Revision && !status.IsReady, "Target status retained the withdrawn revision.");
    }
}
