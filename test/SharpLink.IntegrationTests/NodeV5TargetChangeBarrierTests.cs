namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test, MatrixDataSource]
    public async Task TargetCreationKeepsTheNameAndItsOriginalHandle(
        [Matrix("before", "copy", "published", "immediate")] string phase,
        [Matrix("stop", "writer", "cancel")] string race, [Matrix(false, true)] bool useTry)
    {
        using var journal = new ChangeJournal();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var node = SharpLinkNode.CreateBuilder().Build();
        await using var nodeCleanup = new ChangeCleanup(node);
        await node.StartAsync(ct);
        using var copy = new TargetCopyBarrier(node, phase == "copy", ct);
        var write = new ChangeWrite<RpcTarget>(useTry,
            () => node.CreateTargetAsync("owner", new(copy), caller.Token),
            () => node.TryCreateTargetAsync("owner", new(copy), caller.Token));
        Task stop = Task.CompletedTask;
        RpcTarget? owner = null;
        var published = phase is "published" or "immediate";
        journal.Step("before", new { node.PublisherEpoch, node.State, copy.Copies });

        void Interrupt()
        {
            if (published) owner = node.GetTarget("owner");
            else Check(!node.TryGetTarget("owner", out _), "Preparation already owned the target name.");
            if (owner != null) journal.Stamp("createdBeforeInterrupt", owner.RevisionStamp);
            journal.Step("interrupt", new { phase, race, copy.Copies });
            if (race == "cancel") caller.Cancel();
            else if (race == "stop") stop = node.StopAsync(TimeSpan.Zero, ct);
            else if (!published) owner = node.CreateTargetAsync("owner", new([]), ct).GetAwaiter().GetResult();
            else
            {
                var duplicate = node.TryCreateTargetAsync("owner", new([]), ct).GetAwaiter().GetResult();
                journal.Step("writerB", new { duplicate.Succeeded, duplicate.Code });
                Check(!duplicate.Succeeded && duplicate.Value == null && duplicate.Code == RpcChangeCode.AlreadyExists,
                    "The competing creator took the published name.");
            }
            if (!published && owner != null) journal.Stamp("writerB", owner.RevisionStamp);
        }

        if (published)
        {
            var created = await write.PublishAsync(phase == "published" ? () =>
            {
                Interrupt();
                return Task.CompletedTask;
            }
            : null);
            journal.Stamp("created", created.RevisionStamp);
            if (phase == "immediate") Interrupt();
            Check(ReferenceEquals(owner, created) && created.Name == "owner" && copy.Copies == 1,
                "Creation delivered the wrong target handle.");
        }
        else
        {
            Task Reject() => write.RejectAsync(race switch
            {
                "stop" => RpcChangeCode.InvalidState,
                "writer" => RpcChangeCode.AlreadyExists,
                _ => null
            }, caller.Token);
            if (phase == "copy") await copy.InterruptAsync(Reject, Interrupt);
            else
            {
                Interrupt();
                await Reject();
            }
        }

        await stop.WaitAsync(ct);
        var active = node.TryGetTarget("owner", out var current);
        Check(active == (owner != null && race != "stop") && (!active || current == owner),
            "Target lookup disagrees with the winning creator.");
        journal.Step("lookup", new
        {
            active,
            sameHandle = active && ReferenceEquals(current, owner),
            copy.Copies,
            caller.IsCancellationRequested,
            node.State
        });
        if (owner == null)
        {
            journal.Step("after", new { active, node.State });
            return;
        }
        journal.Stamp("owner", owner.RevisionStamp);
        var original = new RpcChangeRevision(node.PublisherEpoch, owner.RegistrationId, 1);
        Check(owner.RegistrationId != Guid.Empty && owner.RevisionStamp == (original with { Revision = active ? 1 : 2 }),
            "Unexpected initial revision or removal.");
        var withdrawal = await owner.RemoveAsync(owner.RevisionStamp, ct);
        journal.Receipt("withdrawal", withdrawal);
        CheckTargetReceipt(node, withdrawal, original with { Revision = 2 });
        await owner.DisposeAsync().AsTask().WaitAsync(ct);
        Check(withdrawal.Retirement.ReferencesReleased && !node.TryGetTarget("owner", out _),
            "Withdrawing the successful creator leaked a target.");
        journal.Drain("released", withdrawal.Retirement);
        journal.Stamp("after", owner.RevisionStamp);
    }

    [Test, MatrixDataSource]
    public async Task TargetWritersWithoutAConditionObserveTheLastCommittedSnapshot(
        [Matrix("replaceImplicit", "refreshImplicit", "removeImplicit")] string operation, [Matrix(false, true)] bool useTry)
    {
        using var journal = new ChangeJournal();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var node = SharpLinkNode.CreateBuilder().Build();
        await using var nodeCleanup = new ChangeCleanup(node);
        await node.StartAsync(ct);
        var target = await node.CreateTargetAsync("owner", new([]), ct);
        await using var targetCleanup = new ChangeCleanup(target);
        var stamp = target.RevisionStamp;
        journal.Stamp("before", stamp);
        var tail = new TargetTail(target, ct);
        await tail.BeginAsync();
        ChangeReceipt first;
        ChangeReceipt second;
        var publication = new TargetPublication(target, stamp, operation, useTry, ct);
        try
        {
            var write = publication.Write(new([]), Timeout.InfiniteTimeSpan);
            journal.Step("interrupt", "replace");
            first = await target.ReplaceAsync(new([]), Timeout.InfiniteTimeSpan, stamp, ct);
            journal.Receipt("writerB", first);
            var changed = stamp with { Revision = 2 };
            CheckTargetReceipt(node, first, changed);
            var snapshot = target.Current;
            Check(target.RevisionStamp == changed && !first.Retirement.WhenReleased.IsCompleted,
                "The first replacement did not leave the original snapshot draining.");
            second = await write.PublishAsync();
            journal.Receipt("writerA", second);
            CheckTargetReceipt(node, second, stamp with { Revision = 3 });
            Check(second.OperationId != first.OperationId && target.RevisionStamp == second.RevisionStamp &&
                (snapshot == target.Current) == publication.Removes && publication.Resolutions == (publication.Refreshes ? 1 : 0),
                "The second change failed to adopt the live owner's revision on entry.");
            await second.Retirement.WaitAsync(ct);
            journal.Drain("secondReleased", second.Retirement);
            await tail.CheckHeldAsync(first);
        }
        finally { tail.Release(); }
        await tail.CheckReleasedAsync(first);
        CheckTargetReceipt(node, first, stamp with { Revision = 2 });
        CheckTargetReceipt(node, second, stamp with { Revision = 3 });
        Check(target.Revision == 3 && target.SourceRevision == (publication.Refreshes ? 42 : -1) &&
            node.TryGetTarget("owner", out var current) == !publication.Removes && (current == null || current == target),
            "Late retirement undid the later target change.");
        journal.Step("resolver", new { publication.Resolutions, target.SourceRevision });
        journal.Stamp("after", target.RevisionStamp);
    }

    [Test, MatrixDataSource]
    public async Task TargetWritersDiscardSupersededSnapshotsBeforePublication(
        [Matrix("replaceStamp", "replaceNumber", "replaceImplicit", "refreshStamp", "refreshImplicit",
            "removeStamp", "removeNumber", "removeImplicit")] string operation,
        [Matrix("before", "prepared")] string phase, [Matrix("stop", "writer", "cancel")] string race,
        [Matrix(false, true)] bool useTry)
    {
        using var journal = new ChangeJournal();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var node = SharpLinkNode.CreateBuilder().Build();
        await using var nodeCleanup = new ChangeCleanup(node);
        await node.StartAsync(ct);
        var target = await node.CreateTargetAsync("owner", new([]), ct);
        await using var targetCleanup = new ChangeCleanup(target);
        var stamp = target.RevisionStamp;
        journal.Stamp("before", stamp);
        var original = target.Current;
        var publication = new TargetPublication(target, stamp, operation, useTry, caller.Token);
        var before = phase == "before";
        using var copy = new TargetCopyBarrier(node, !before, ct);
        var write = publication.Write(new(copy), Timeout.InfiniteTimeSpan);
        Task stop = Task.CompletedTask;
        ChangeReceipt? winner = null;
        RpcTarget? successor = null;
        var withdraw = before && publication.Implicit && race == "writer";

        void Interrupt()
        {
            Check(target.RevisionStamp == stamp && target.Current == original && node.GetTarget("owner") == target,
                "The interrupted writer already changed the target.");
            journal.Step("interrupt", new { phase, race, copy.Copies });
            if (race == "cancel") caller.Cancel();
            else if (race == "stop") stop = node.StopAsync(TimeSpan.Zero, ct);
            else if (withdraw)
            {
                winner = target.RemoveAsync(stamp, ct).GetAwaiter().GetResult();
                journal.Step("writerB", new { winner.OperationId, winner.RevisionStamp });
                successor = node.CreateTargetAsync("owner", new([]), ct).GetAwaiter().GetResult();
            }
            else
            {
                var other = target.ReplaceAsync(new([]), Timeout.InfiniteTimeSpan, stamp, ct);
                Check(other.IsCompletedSuccessfully, "An empty replacement needed asynchronous warm-up.");
                winner = other.GetAwaiter().GetResult();
                journal.Step("writerB", new { winner.OperationId, winner.RevisionStamp });
            }
        }

        Task Reject() => write.RejectAsync(race == "cancel" ? null : RpcChangeCode.Conflict, caller.Token);
        if (before)
        {
            Interrupt();
            // An implicit removal started after a withdrawal joins its receipt.
            if (publication.Removes && publication.Implicit && race != "cancel")
            {
                var joined = await write.PublishAsync();
                journal.Step("writerA", new { joined.OperationId, reused = ReferenceEquals(joined, target.Removed) });
                Check(ReferenceEquals(joined, target.Removed), "Implicit removal lost the earlier withdrawal.");
            }
            else await Reject();
        }
        else if (publication.Removes) await AtNodeChangeGate(node, Reject, Interrupt).WaitAsync(ct);
        else await copy.InterruptAsync(Reject, Interrupt);
        await stop.WaitAsync(ct);
        journal.Step("preparation", new
        {
            copy.Copies,
            publication.Resolutions,
            target.SourceRevision,
            caller.IsCancellationRequested,
            node.State,
            sameSnapshot = original == target.Current
        });

        Check(copy.Copies == (!before && !publication.Removes ? 1 : 0) &&
            publication.Resolutions == (!before && publication.Refreshes ? 1 : 0) && target.SourceRevision == -1,
            "Preparation ran out of order or a lost resolution was published.");
        var next = stamp with { Revision = 2 };
        Check(target.RevisionStamp == (race == "cancel" ? stamp : next) &&
            (original != target.Current) == (race == "writer" && !withdraw),
            "A rejected change rewrote the target snapshot or revision.");
        if (race == "stop") winner = await target.RemoveAsync(next, ct);
        if (race != "cancel")
        {
            journal.Receipt("winner", winner);
            CheckTargetReceipt(node, winner!, next);
            await winner!.Retirement.WaitAsync(ct);
            journal.Drain("winnerReleased", winner.Retirement);
        }
        if (withdraw)
        {
            await target.DisposeAsync().AsTask().WaitAsync(ct);
            Check(successor != null && successor.RegistrationId != target.RegistrationId &&
                successor.Revision == 1 && node.GetTarget("owner") == successor,
                "The displaced writer affected a new owner of the name.");
        }
        else if (race == "stop") Check(!node.TryGetTarget("owner", out _), "A stopped target reappeared.");
        else Check(node.GetTarget("owner") == target, "The original target disappeared.");
        if (successor != null) journal.Stamp("successor", successor.RevisionStamp);
        journal.Stamp("after", target.RevisionStamp);
    }
}
