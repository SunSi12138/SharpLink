namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    private sealed class TargetReceiptClock(ManualResetEventSlim resume, CancellationToken guard) : TimeProvider
    {
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            return state is DeadlineCancellation ? new PausedTimer(timer, Entered, resume, guard) : timer;
        }

        private sealed class PausedTimer(ITimer timer, TaskCompletionSource entered, ManualResetEventSlim resume,
            CancellationToken guard) : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => timer.Change(dueTime, period);
            public ValueTask DisposeAsync() => timer.DisposeAsync();
            public void Dispose()
            {
                timer.Dispose();
                // ChangeAsync disposes its deadline after PublishTarget, before returning the receipt.
                if (entered.TrySetResult()) resume.Wait(guard);
            }
        }
    }

    [Test]
    [Arguments("replace", "cancel")]
    [Arguments("replace", "remove")]
    [Arguments("replace", "stop")]
    [Arguments("tryReplace", "cancel")]
    [Arguments("tryReplace", "remove")]
    [Arguments("tryReplace", "stop")]
    [Arguments("refresh", "cancel")]
    [Arguments("refresh", "remove")]
    [Arguments("refresh", "stop")]
    [Arguments("tryRefresh", "cancel")]
    [Arguments("tryRefresh", "remove")]
    [Arguments("tryRefresh", "stop")]
    public async Task TargetChangeKeepsItsReceiptWhenInterruptedDuringDeadlineCleanup(string operation, string interruption)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var resume = new ManualResetEventSlim();
        var clock = new TargetReceiptClock(resume, ct);
        await using var node = SharpLinkNode.CreateBuilder().ConfigureRuntime(b => b.UseTimeProvider(clock)).Build();
        await node.StartAsync(ct);
        await using var target = await node.CreateTargetAsync("target", new([]), ct);
        var initial = target.RevisionStamp;
        var original = target.Current;
        var published = initial with { Revision = 2 };
        var timeout = TimeSpan.FromMinutes(1);
        static ValueTask<NodeTargetResolution> Resolve(CancellationToken _) => new(new NodeTargetResolution(42, new([])));

        var pending = Task.Run(async () =>
        {
            if (operation == "replace") return await target.ReplaceAsync(new([]), timeout, initial, caller.Token);
            if (operation == "refresh") return await target.RefreshAsync(Resolve, timeout, initial, caller.Token)
                ?? throw new InvalidOperationException("A fresh resolution was ignored.");
            var result = operation == "tryReplace"
                ? await target.TryReplaceAsync(new([]), timeout, initial, caller.Token)
                : await target.TryRefreshAsync(Resolve, timeout, initial, caller.Token);
            Check(result.Succeeded, "The published target change was reported as rejected.");
            return result.Value!;
        }, ct);

        ChangeReceipt? withdrawn = null;
        try
        {
            if (await Task.WhenAny(clock.Entered.Task, pending).WaitAsync(ct) == pending) await pending;
            Check(clock.Entered.Task.IsCompletedSuccessfully && !pending.IsCompleted && target.RevisionStamp == published &&
                target.Current != original && node.GetTarget(target.Name) == target,
                "Deadline cleanup did not pause between publication and receipt delivery.");
            if (interruption == "cancel") await caller.CancelAsync();
            else if (interruption == "remove") withdrawn = await target.RemoveAsync(published, ct);
            else
            {
                await node.StopAsync(TimeSpan.Zero, ct);
                Check(target.Revision == 3 && !node.TryGetTarget(target.Name, out _), "Stop did not withdraw the new snapshot.");
                withdrawn = await target.RemoveAsync(target.RevisionStamp, ct);
            }
            ct.ThrowIfCancellationRequested();
            Check(!pending.IsCompleted, "The change returned before the competing action completed.");
        }
        finally { resume.Set(); }

        var receipt = await pending.WaitAsync(ct);
        Check(receipt.RevisionStamp == published && ReferenceEquals(node.TryGetChange(receipt.OperationId).Value, receipt),
            "A later action replaced the original publication receipt.");
        await receipt.Retirement.WaitAsync(ct);
        if (withdrawn == null)
            Check(target.RevisionStamp == published && node.GetTarget(target.Name) == target,
                "Late cancellation rolled back a published target.");
        else
        {
            Check(target.Revision == 3 && withdrawn.RevisionStamp == target.RevisionStamp &&
                withdrawn.OperationId != receipt.OperationId && !node.TryGetTarget(target.Name, out _) &&
                ReferenceEquals(node.TryGetChange(withdrawn.OperationId).Value, withdrawn),
                "Withdrawal lost its independent receipt or resurrected the target.");
            await withdrawn.Retirement.WaitAsync(ct);
        }
    }
}
