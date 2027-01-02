namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test, MatrixDataSource, NotInParallel]
    public Task GroupWithdrawalKeepsOneReceiptForPrimaryAndCandidate(
        [Matrix("before", "gate", "committed", "drain")] string phase,
        [Matrix("stop", "writer", "cancel")] string interruption,
        [Matrix("stamp", "number", "omitted")] string condition, bool viaTry)
        => RunGroupWithdrawal(phase, interruption, condition, viaTry, dispose: false);

    [Test, MatrixDataSource, NotInParallel]
    public Task GroupDisposalJoinsTheSamePhysicalWithdrawal(
        [Matrix("before", "gate", "committed", "drain")] string phase,
        [Matrix("stop", "writer")] string interruption)
        => RunGroupWithdrawal(phase, interruption, "omitted", viaTry: false, dispose: true);

    private static async Task RunGroupWithdrawal(string phase, string interruption, string condition, bool viaTry, bool dispose)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var caller = new CancellationTokenSource();
        var ct = guard.Token;
        await using var trial = new GroupTrial(ct);
        await trial.Start();
        var group = await trial.Create(false, ct).PublishAsync();
        var rollout = await group.StageServiceAsync(trial.Manifest.OwnerAssembly, group.RevisionStamp, ct);
        var stagedChange = group.LastChange;
        var stamp = group.RevisionStamp;
        var primary = group.Primary;
        var staged = group.Staged!;
        var first = primary[trial.Id];
        var candidate = staged[trial.Id];
        await using var primaryLease = await trial.HoldStream(first);
        await using var candidateLease = await trial.HoldStream(candidate);
        var old = (Counter)primaryLease.Instance;
        var next = (Counter)candidateLease.Instance;
        await using var items = next.Count(2, ct).GetAsyncEnumerator(ct);
        Check(await items.MoveNextAsync() && items.Current == 10, "The staged stream did not start.");
        Check(old != next && trial.Assets.Usage.Services == 4, "Both generations must be live before withdrawal.");

        var early = phase is "before" or "gate";
        var remove = GroupTrial.Remove(group, condition, stamp, viaTry, caller.Token);
        Task<ChangeReceipt>? winner = null;
        Task? stop = null, competitor = null, disposing = null;
        ChangeReceipt? observed = null;

        void Interrupt()
        {
            if (early) trial.CheckDirectory(group, 2);
            else
            {
                trial.CheckDirectory(null, 3);
                observed = group.LastChange;
            }
            if (interruption == "cancel") caller.Cancel();
            else if (interruption == "stop") stop = trial.Node.StopAsync(TimeSpan.Zero, ct);
            else if (early) winner = group.RemoveServiceAsync(stamp, ct).AsTask();
            else
                competitor = GroupTrial.Remove(group, condition == "number" ? "number" : "stamp", stamp, viaTry, ct)
                    .RejectAsync(RpcChangeCode.Conflict, ct);
        }

        Task BeforeRead() { Interrupt(); return stop ?? competitor ?? Task.CompletedTask; }
        Task Reject() => remove.RejectAsync(interruption == "cancel" ? null : RpcChangeCode.Conflict, caller.Token);

        // Remove has no callback between capturing the revision and entering the
        // node gate. Dispose uses a null revision and always joins an earlier removal.
        if (phase == "before") Interrupt();
        ChangeReceipt? delivered = null;
        if (dispose)
        {
            var pending = phase == "gate"
                ? AtNodeChangeGate(trial.Node, group.DisposeAsync, Interrupt)
                : group.DisposeAsync();
            if (phase == "committed") Interrupt();
            disposing = pending.AsTask();
        }
        else if (phase == "gate")
            await AtNodeChangeGate(trial.Node, Reject, Interrupt).WaitAsync(ct);
        else if (phase == "before" && (condition != "omitted" || interruption == "cancel"))
            await Reject();
        else delivered = await remove.PublishAsync(phase == "committed" ? BeforeRead : null);

        if (phase == "drain")
        {
            // Advance beyond publication: one displaced generation has actually
            // exited, but the staged stream still prevents the shared completion.
            await primaryLease.DisposeAsync();
            await first.Drain.Completion.Task.WaitAsync(ct);
            Check(old.Released == 1 && next.Released == 0 && disposing?.IsCompleted != true,
                "Disposal escaped while the staged generation was still active.");
            Interrupt();
        }
        if (stop != null) await stop.WaitAsync(ct);
        if (competitor != null) await competitor.WaitAsync(ct);
        if (early && interruption == "cancel")
        {
            trial.CheckDirectory(group, 2);
            Check(group.RevisionStamp == stamp && ReferenceEquals(group.LastChange, stagedChange) &&
                group.Rollout == rollout && group.Primary == primary && group.Staged == staged &&
                old.Released == 0 && next.Released == 0 && trial.Assets.Usage.Services == 4,
                "A canceled withdrawal changed the group or lost a stream.");
            // A fresh token and the original condition must still be usable.
            delivered = await group.RemoveServiceAsync(stamp, ct);
        }

        var withdrawal = group.LastChange;
        trial.CheckDirectory(null, 3);
        trial.CheckReceipt(group, stagedChange, 2);
        trial.CheckReceipt(group, withdrawal, 3);
        Check(group.RevisionStamp == withdrawal.RevisionStamp && group.Primary.Count == 0 &&
            group.Staged == null && group.Rollout == null && ReferenceEquals(group.Removed, withdrawal) &&
            (winner == null || ReferenceEquals(await winner, withdrawal)) &&
            (observed == null || ReferenceEquals(observed, withdrawal)) &&
            (delivered == null || ReferenceEquals(delivered, withdrawal)),
            "The primary and staged group did not share one withdrawal receipt.");
        Check((await group.TryRemoveServiceAsync(stamp, ct)).Code == RpcChangeCode.Conflict &&
            ReferenceEquals(withdrawal, await group.RemoveServiceAsync(withdrawal.RevisionStamp, ct)) &&
            ReferenceEquals(withdrawal, (await group.TryRemoveServiceAsync(cancellationToken: ct)).Value),
            "Old conditions and repeated withdrawal were not distinguished.");

        var joined = group.DisposeAsync().AsTask();
        var nodeDisposal = stop == null ? null : trial.Node.DisposeAsync().AsTask();
        await CheckGroupObservers(withdrawal.Retirement, phase == "drain" ? 1 : 2, ct);
        if (phase != "drain")
        {
            Check(old.Released == 0, "The old activation was released with a stream still admitted.");
            await primaryLease.DisposeAsync();
            await first.Drain.Completion.Task.WaitAsync(ct);
        }
        Check(old.Released == 1 && next.Released == 0 && !joined.IsCompleted &&
            disposing?.IsCompleted != true && nodeDisposal?.IsCompleted != true &&
            !withdrawal.Retirement.WhenReleased.IsCompleted && withdrawal.Retirement.RemainingStreams == 1 &&
            await items.MoveNextAsync() && items.Current == 11 && !await items.MoveNextAsync(),
            "Withdrawal or disposal skipped the last staged lease.");
        await candidateLease.DisposeAsync();
        await joined.WaitAsync(ct);
        if (disposing != null) await disposing.WaitAsync(ct);
        if (nodeDisposal != null) await nodeDisposal.WaitAsync(ct);
        CheckGroupReleased(withdrawal.Retirement);
        await withdrawal.Retirement.WaitAsync(ct);
        Check(await withdrawal.Retirement.DrainAsync(TimeSpan.Zero, ct), "A later drain lost the completed withdrawal.");
        await trial.Finish();
        trial.CheckReceipt(group, withdrawal, 3);
        Check(old.Released == 1 && next.Released == 1 && ReferenceEquals(group.LastChange, withdrawal),
            "Repeated disposal lost or repeated cleanup.");
    }

    private static async Task CheckGroupObservers(Retirement retirement, int leases, CancellationToken ct)
    {
        using var wait = new CancellationTokenSource();
        using var drain = new CancellationTokenSource();
        var observer = retirement.WaitAsync(wait.Token);
        var grace = retirement.DrainAsync(TimeSpan.FromMinutes(1), drain.Token);
        Check(!observer.IsCompleted && !grace.IsCompleted, "The observer did not enter the pending retirement.");
        wait.Cancel();
        await ExpectAsync<OperationCanceledException>(() => observer.WaitAsync(ct), e => e.CancellationToken == wait.Token);
        Check(!grace.IsCompleted, "Canceling one observer interrupted another.");
        drain.Cancel();
        await ExpectAsync<OperationCanceledException>(() => grace.WaitAsync(ct), e => e.CancellationToken == drain.Token);
        Check(!retirement.ReferencesReleased && !retirement.WhenReleased.IsCompleted &&
            retirement.RemainingCalls == leases && retirement.RemainingStreams == leases,
            "Canceling an observer released a physical lease.");
    }

    private static void CheckGroupReleased(Retirement retirement)
        => Check(retirement is { ReferencesReleased: true, RemainingCalls: 0, RemainingStreams: 0 } &&
            retirement.WhenReleased.IsCompletedSuccessfully, "Physical retirement did not finish.");
}
