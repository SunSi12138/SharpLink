namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test, MatrixDataSource, NotInParallel]
    public async Task GroupCreationKeepsOneOwnerAcrossPublication(
        [Matrix("before", "prepared", "committed", "immediate")] string phase,
        [Matrix("stop", "writer", "cancel")] string interruption, bool viaTry)
    {
        using var journal = new ChangeJournal();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var caller = new CancellationTokenSource();
        var ct = guard.Token;
        await using var trial = new GroupTrial(ct);
        await trial.Start();
        var create = trial.Create(viaTry, caller.Token);
        var early = phase is "before" or "prepared";
        RpcServiceGroup? published = null;
        ChangeReceipt? first = null;
        Task<RpcServiceGroup>? winner = null;
        Task? second = null, disposal = null;
        journal.Step("before", new
        {
            trial.Node.PublisherEpoch,
            trial.Id,
            trial.Sibling,
            trial.Manifest.Reads,
            trial.Assets.Usage.Services,
            trial.Owners,
            trial.Publications
        });

        void Interrupt()
        {
            if (early)
            {
                trial.CheckDirectory(null, 0);
                if (phase == "prepared")
                    Check(trial.Assets.Usage.Services == 1, "The first member was not prepared yet.");
            }
            else
            {
                published = trial.Current;
                first = published.LastChange;
                trial.CheckDirectory(published, 1);
                journal.Receipt("published", first);
                journal.Drain("immediate", first.Retirement);
            }
            journal.Step("interrupt", new { phase, interruption, trial.Manifest.Reads });
            if (interruption == "cancel") caller.Cancel();
            else if (interruption == "writer")
            {
                var competitor = trial.Create(viaTry, ct);
                if (early) winner = competitor.PublishAsync();
                else second = competitor.RejectAsync(RpcChangeCode.AlreadyExists, ct);
            }
            else
            {
                second = trial.Node.StopAsync(TimeSpan.Zero, ct);
                if (phase == "prepared")
                {
                    disposal = trial.Node.DisposeAsync().AsTask();
                    Check(!disposal.IsCompleted, "Disposal ignored a preparing group.");
                }
            }
        }

        if (early)
        {
            Task Reject() => create.RejectAsync(interruption switch
            {
                "cancel" => null,
                "stop" => RpcChangeCode.InvalidState,
                _ => RpcChangeCode.AlreadyExists
            }, caller.Token);
            if (phase == "prepared") await trial.DuringPreparation(Reject, Interrupt);
            else
            {
                Interrupt();
                var reads = trial.Manifest.Reads;
                await Reject();
                if (interruption != "writer")
                    Check(trial.Manifest.Reads == reads, "Pre-cancellation or stop still prepared a group.");
            }
            if (winner != null)
            {
                published = await winner;
                first = published.LastChange;
            }
        }
        else
        {
            Task BeforeRead() { Interrupt(); return second ?? Task.CompletedTask; }
            var handle = await create.PublishAsync(phase == "committed" ? BeforeRead : null);
            if (phase == "immediate") Interrupt();
            Check(ReferenceEquals(published, handle), "The published group did not reach its caller.");
        }
        if (second != null) await second.WaitAsync(ct);
        if (disposal != null) await disposal.WaitAsync(ct);
        journal.Step("eventObserved", new
        {
            trial.Node.State,
            caller.IsCancellationRequested,
            trial.Manifest.Reads,
            Completed = second?.IsCompletedSuccessfully,
            Disposed = disposal?.IsCompletedSuccessfully
        });
        journal.Receipt("winner", first);
        if (published == null) trial.CheckDirectory(null, 0);
        else
        {
            trial.CheckReceipt(published, first!, 1);
            CheckGroupReleased(first!.Retirement);
            if (interruption == "stop")
            {
                trial.CheckDirectory(null, 2);
                trial.CheckReceipt(published, published.LastChange, 2);
                Check(ReferenceEquals(published.Removed, published.LastChange), "Stop lost its own withdrawal.");
            }
            else
            {
                trial.CheckDirectory(published, 1);
                Check(ReferenceEquals(published.LastChange, first), "Another creator replaced the winner.");
            }
            await published.DisposeAsync().AsTask().WaitAsync(ct);
            CheckGroupReleased(published.LastChange.Retirement);
            journal.Receipt("withdrawal", published.LastChange);
            journal.Drain("released", published.LastChange.Retirement);
        }
        await trial.Finish();
        journal.Step("after", new { trial.Node.State, Revision = published?.Revision, trial.Assets.References });
    }

    [Test, MatrixDataSource, NotInParallel]
    public async Task GroupReplacementChecksTheOriginalRevisionBeforeExchange(
        [Matrix("before", "prepared")] string phase, [Matrix("stop", "writer", "cancel")] string interruption,
        [Matrix("stamp", "number", "omitted")] string condition, bool single, bool viaTry)
    {
        using var journal = new ChangeJournal();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var caller = new CancellationTokenSource();
        var ct = guard.Token;
        await using var trial = new GroupTrial(ct);
        await trial.Start();
        var group = await trial.Create(false, ct).PublishAsync();
        var original = group.Primary;
        var first = group.LastChange;
        var stamp = group.RevisionStamp;
        var write = trial.Replace(group, single, condition, stamp, viaTry, caller.Token);
        Task<ChangeReceipt>? competitor = null;
        Task? stop = null, disposal = null;
        journal.Stamp("before", stamp);
        journal.Receipt("original", first);

        void Interrupt()
        {
            trial.CheckDirectory(group, 1);
            Check(group.Primary == original && group.RevisionStamp == stamp, "Preparation changed the original group.");
            if (phase == "prepared")
                Check(trial.Assets.Usage.Services == (single ? 2 : 3), "Preparation lost a member or displaced a live one.");
            journal.Step("interrupt", new { phase, interruption, trial.Manifest.Reads });
            if (interruption == "cancel") caller.Cancel();
            else if (interruption == "writer")
                competitor = trial.Replace(group, !single, "stamp", stamp, viaTry, ct).PublishAsync();
            else
            {
                stop = trial.Node.StopAsync(TimeSpan.Zero, ct);
                if (phase == "prepared")
                {
                    disposal = trial.Node.DisposeAsync().AsTask();
                    Check(!disposal.IsCompleted, "Disposal ignored a preparing replacement.");
                }
            }
        }

        Task Reject()
        {
            if (interruption == "cancel") return write.RejectAsync(null, caller.Token);
            // Stop changes the revision. A stale full stamp is rejected before
            // checking node state, whereas the numeric path checks state first.
            var stale = interruption == "writer" || phase == "before" && condition == "stamp";
            return write.RejectAsync(stale ? RpcChangeCode.Conflict : RpcChangeCode.InvalidState, caller.Token);
        }

        if (phase == "prepared") await trial.DuringPreparation(Reject, Interrupt);
        else
        {
            Interrupt();
            var reads = trial.Manifest.Reads;
            if (interruption == "writer" && condition == "omitted")
            {
                // No revision has been captured yet. This is a new write over B.
                var prior = group.Primary;
                var next = await write.PublishAsync();
                CheckReplacement(trial, group, prior, single);
                trial.CheckReceipt(group, next, 3, single);
                await next.Retirement.WaitAsync(ct);
                journal.Drain("writerAReleased", next.Retirement);
            }
            else
            {
                await Reject();
                if (condition == "stamp" || interruption != "writer")
                    Check(trial.Manifest.Reads == reads, "A rejected condition still read the manifest.");
            }
        }

        trial.CheckReceipt(group, first, 1);
        if (competitor != null)
        {
            var change = await competitor;
            journal.Receipt("writerB", change);
            trial.CheckReceipt(group, change, 2, !single);
            await change.Retirement.WaitAsync(ct);
            journal.Drain("writerBReleased", change.Retirement);
            if (group.Revision == 2)
            {
                Check(ReferenceEquals(group.LastChange, change), "The original writer overwrote its competitor.");
                CheckReplacement(trial, group, original, !single);
            }
            trial.CheckDirectory(group, phase == "before" && condition == "omitted" ? 3 : 2);
        }
        else if (stop != null)
        {
            await stop.WaitAsync(ct);
            if (disposal != null) await disposal.WaitAsync(ct);
            trial.CheckDirectory(null, 2);
            trial.CheckReceipt(group, group.LastChange, 2);
            Check(ReferenceEquals(group.Removed, group.LastChange), "Stop failed to withdraw the original group.");
        }
        else
        {
            trial.CheckDirectory(group, 1);
            Check(group.Primary == original && ReferenceEquals(group.LastChange, first),
                "Cancellation invalidated an original route.");
        }
        journal.Step("eventObserved", new
        {
            trial.Node.State,
            caller.IsCancellationRequested,
            trial.Manifest.Reads,
            Stopped = stop?.IsCompletedSuccessfully,
            Disposed = disposal?.IsCompletedSuccessfully
        });
        journal.Receipt("current", group.LastChange);
        await trial.Finish();
        journal.Drain("released", group.LastChange.Retirement);
        journal.Receipt("after", group.LastChange);
    }

    private static void CheckReplacement(GroupTrial trial, RpcServiceGroup group,
        Dictionary<long, ServiceGeneration> previous, bool single)
    {
        ChangeJournal.Current?.Step("replacement", new
        {
            single,
            Previous = previous[trial.Id].Generation,
            Current = group.Primary[trial.Id].Generation,
            PreviousSibling = previous[trial.Sibling].Generation,
            CurrentSibling = group.Primary[trial.Sibling].Generation
        });
        Check(group.Primary[trial.Id] != previous[trial.Id] &&
            (group.Primary[trial.Sibling] == previous[trial.Sibling]) == single,
            "Partial and whole replacement displaced the wrong generations.");
    }

    [Test, MatrixDataSource, NotInParallel]
    public async Task GroupReplacementKeepsItsReceiptAndStreamUntilRelease(
        [Matrix("committed", "drain")] string phase, [Matrix("stop", "writer", "cancel")] string interruption,
        [Matrix("stamp", "number", "omitted")] string condition, bool single, bool viaTry)
    {
        using var journal = new ChangeJournal();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var caller = new CancellationTokenSource();
        var ct = guard.Token;
        await using var trial = new GroupTrial(ct);
        await trial.Start();
        var group = await trial.Create(false, ct).PublishAsync();
        var original = group.Primary;
        var stamp = group.RevisionStamp;
        await using var stream = await trial.HoldStream(original[trial.Id]);
        var old = (Counter)stream.Instance;
        await using var items = old.Count(2, ct).GetAsyncEnumerator(ct);
        Check(await items.MoveNextAsync() && items.Current == 10, "The original stream did not start.");
        var write = trial.Replace(group, single, condition, stamp, viaTry, caller.Token);
        ChangeReceipt? published = null;
        Task? second = null;
        journal.Stamp("before", stamp);
        journal.Receipt("original", group.LastChange);

        void Interrupt()
        {
            published = group.LastChange;
            trial.CheckDirectory(group, 2);
            CheckReplacement(trial, group, original, single);
            journal.Receipt("published", published);
            journal.Drain("held", published.Retirement);
            journal.Step("interrupt", new { phase, interruption, trial.Manifest.Reads });
            if (interruption == "cancel") caller.Cancel();
            else if (interruption == "writer")
            {
                var reads = trial.Manifest.Reads;
                second = trial.Replace(group, single, condition == "number" ? "number" : "stamp", stamp, viaTry, ct)
                    .RejectAsync(RpcChangeCode.Conflict, ct);
                if (condition != "number")
                    Check(reads == trial.Manifest.Reads, "The losing full condition read the manifest.");
            }
            else second = trial.Node.StopAsync(TimeSpan.Zero, ct);
        }

        Task BeforeRead() { Interrupt(); return second ?? Task.CompletedTask; }
        var change = await write.PublishAsync(phase == "committed" ? BeforeRead : null);
        if (phase == "drain") Interrupt();
        if (second != null) await second.WaitAsync(ct);
        journal.Step("eventObserved", new
        {
            trial.Node.State,
            caller.IsCancellationRequested,
            trial.Manifest.Reads,
            Completed = second?.IsCompletedSuccessfully
        });
        journal.Receipt("current", group.LastChange);
        Check(ReferenceEquals(change, published), "The writer received a different publication.");
        trial.CheckReceipt(group, change, 2, single);
        Task? disposing = null;
        Counter? current = null;
        if (interruption == "stop")
        {
            trial.CheckDirectory(null, 3);
            trial.CheckReceipt(group, group.LastChange, 3);
            Check(ReferenceEquals(group.LastChange, group.Removed), "Stop did not publish its own withdrawal.");
            disposing = trial.Node.DisposeAsync().AsTask();
        }
        else
        {
            trial.CheckDirectory(group, 2);
            Check(ReferenceEquals(group.LastChange, change), "A stale write changed the group.");
            await using var next = await trial.HoldStream(group.Primary[trial.Id]);
            current = (Counter)next.Instance;
            Check(current != old && (current == trial.Borrowed) == single, "Admission selected the wrong replacement.");
        }
        await CheckGroupObservers(change.Retirement, 1, ct);
        journal.Drain("observersCanceled", change.Retirement);
        Check(old.Released == 0 && disposing?.IsCompleted != true && await items.MoveNextAsync() &&
            items.Current == 11 && !await items.MoveNextAsync(),
            "The old stream lost its service before returning its lease.");
        await stream.DisposeAsync();
        await change.Retirement.WaitAsync(ct);
        CheckGroupReleased(change.Retirement);
        journal.Drain("released", change.Retirement);
        Check(await change.Retirement.DrainAsync(TimeSpan.Zero, ct), "A later drain lost the completed replacement.");
        Check(old.Released == 1 && current?.Released is null or 0, "The wrong service was released.");
        if (disposing != null) await disposing.WaitAsync(ct);
        await trial.Finish();
        trial.CheckReceipt(group, change, 2, single);
        Check(old.Released == 1 && (current == null || current.Released == (single ? 0 : 1)),
            "The node did not dispose exactly its owned activations.");
        journal.Receipt("withdrawal", group.LastChange);
        journal.Step("after", new
        {
            group.Revision,
            OldReleased = old.Released,
            CurrentReleased = current?.Released,
            trial.Assets.References
        });
    }
}
