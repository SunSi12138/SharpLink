using CounterService = SharpLink.RpcService<SharpLink.IntegrationTests.INodeV5Counter>;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test, MatrixDataSource]
    public async Task SingleServiceCreationKeepsOneOwner(
        [Matrix("instance", "factory")] string source, [Matrix(false, true)] bool useTry,
        [Matrix("before", "prepared", "published", "immediate")] string phase,
        [Matrix("stop", "writer", "cancel")] string race)
    {
        using var journal = new ChangeJournal();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        using var caller = new CancellationTokenSource();
        var manifest = new SingleChangeManifest();
        var node = manifest.Build();
        await using var nodeCleanup = new ChangeCleanup(node);
        await using var module = await node.ImportModuleAsync(manifest.OwnerAssembly, ct);
        var assets = module.Assets!;
        await node.StartAsync(ct);
        var offer = new SingleOffer(node, source == "factory", 1);
        var rival = new SingleOffer(node, source == "factory", 2);
        var write = offer.Create(useTry, caller.Token);
        var competing = rival.Create(useTry, ct);
        var published = phase is "published" or "immediate";
        var stopped = race == "stop";
        CounterService? winner = null;
        ChangeReceipt? receipt = null;
        Task? stop = null;
        Task<CounterService>? second = null;
        journal.Step("before", new
        {
            node.PublisherEpoch,
            manifest.Contract,
            manifest.Reads,
            Owner = manifest.Current(node)?.RegistrationId,
            Publications = SingleChangeManifest.History(node).Count
        });

        void Interrupt()
        {
            journal.Step("interrupt", new { phase, race, manifest.Reads });
            if (stopped) stop = node.StopAsync(TimeSpan.Zero, ct);
            else if (race == "writer")
            {
                second = competing.PublishAsync();
                Check(second.IsCompletedSuccessfully, "Competing creation did not commit before resumption.");
            }
            else caller.Cancel();
        }

        async Task AfterCommit()
        {
            winner = manifest.Current(node)!;
            receipt = winner.LastChange;
            manifest.CheckLatest(winner, receipt, 1, removed: false);
            CheckSingleRelease(receipt);
            journal.Receipt("published", receipt);
            if (race == "writer")
            {
                journal.Step("interrupt", new { phase, race, manifest.Reads });
                await competing.RejectAsync(RpcChangeCode.AlreadyExists, ct);
            }
            else Interrupt();
        }

        if (!published)
        {
            RpcChangeCode? code = race == "cancel" ? null : stopped ? RpcChangeCode.InvalidState : RpcChangeCode.AlreadyExists;
            Task Reject() => write.RejectAsync(code, caller.Token);
            if (phase == "before")
            {
                Interrupt();
                var reads = manifest.Reads;
                await Reject();
                if (race != "writer") Check(manifest.Reads == reads, "Rejected creation read the manifest.");
            }
            else
                await manifest.AtStubAsync(node, Reject, () =>
                {
                    Check(manifest.Current(node) == null && assets.Usage.Operations == 1, "Candidate escaped preparation.");
                    journal.Step("preparing", new { assets.Usage.Operations, manifest.Reads });
                    Interrupt();
                    if (stopped) Check(!node.ProducersDrained.IsCompleted, "Stop lost a preparing creator.");
                }, ct);
            if (second != null)
            {
                winner = await second;
                receipt = winner.LastChange;
            }
        }
        else
        {
            var delivered = await write.PublishAsync(phase == "published" ? AfterCommit : null);
            if (phase == "immediate") await AfterCommit();
            Check(ReferenceEquals(delivered, winner), "Creation did not deliver the published handle.");
        }

        if (stop != null) await stop;
        journal.Step("interruptionObserved", new
        {
            node.State,
            caller.IsCancellationRequested,
            manifest.Reads,
            Stopped = stop?.IsCompletedSuccessfully
        });
        journal.Receipt("winner", receipt);
        if (winner != null) journal.Receipt("current", winner.LastChange);
        if (winner == null)
            Check(manifest.Current(node) == null && SingleChangeManifest.History(node).Count == 0,
                "Failed creation left a publication.");
        else
        {
            manifest.CheckReceipt(winner, receipt!, 1);
            CheckSingleRelease(receipt!);
            if (stopped) manifest.CheckLatest(winner, winner.LastChange, 2, removed: true);
            else
            {
                manifest.CheckLatest(winner, receipt!, 1, removed: false);
                await manifest.CheckRouteAsync(winner, published ? offer.Instance : rival.Instance, ct);
            }
            await winner.DisposeAsync().AsTask().WaitAsync(ct);
            manifest.CheckLatest(winner, winner.LastChange, 2, removed: true);
            CheckSingleRelease(winner.LastChange);
            journal.Receipt("withdrawal", winner.LastChange);
            journal.Drain("released", winner.LastChange.Retirement);
            manifest.CheckReceipt(winner, receipt!, 1);
        }
        await node.DisposeAsync().AsTask().WaitAsync(ct);
        Check(assets.Usage == default, "A losing creator kept the module alive.");
        offer.CheckOwnership(published && !stopped);
        rival.CheckOwnership(!published && race == "writer");
        journal.Step("after", new
        {
            node.State,
            assets.References,
            Revision = winner?.Revision,
            Publications = SingleChangeManifest.History(node).Count,
            offer.Activations,
            offer.Instance.Released,
            RivalActivations = rival.Activations,
            RivalReleased = rival.Instance.Released
        });
    }

    [Test, MatrixDataSource]
    public async Task SingleServiceChangeRechecksBeforeCommit(
        [Matrix("instance", "factory", "remove")] string operation, [Matrix(false, true)] bool useTry,
        [Matrix("stamp", "number", "implicit")] string condition, [Matrix("before", "prepared")] string phase,
        [Matrix("stop", "writer", "cancel")] string race)
    {
        using var journal = new ChangeJournal();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        using var caller = new CancellationTokenSource();
        var manifest = new SingleChangeManifest();
        var node = manifest.Build();
        await using var nodeCleanup = new ChangeCleanup(node);
        await using var module = await node.ImportModuleAsync(manifest.OwnerAssembly, ct);
        var assets = module.Assets!;
        await node.StartAsync(ct);
        var old = new Counter(1);
        var other = new Counter(2);
        var offer = new SingleOffer(node, operation == "factory", 3);
        var service = await node.CreateServiceAsync<INodeV5Counter>(_ => old, RpcLifetime.Singleton, Expose.On("api"), ct);
        await using var held = await service.AcquireGatewayAsync("api", manifest.Add, new("held", null), ct);
        var original = service.LastChange;
        var stamp = service.RevisionStamp;
        var remove = operation == "remove";
        var before = phase == "before";
        var write = remove ? SingleRemoval(service, condition, stamp, useTry, caller.Token)
            : offer.Replace(service, condition, stamp, useTry, caller.Token);
        // An omitted condition samples the revision on entry. A withdrawal
        // before entry leaves it no new live generation that it could update.
        var withdraw = remove || before && condition == "implicit";
        var join = remove && before && condition == "implicit" && race != "cancel";
        ValueTask<ChangeReceipt>? second = null;
        Task? stop = null;
        journal.Stamp("before", stamp);
        journal.Receipt("original", original);

        void Interrupt()
        {
            journal.Step("interrupt", new { phase, race, manifest.Reads });
            if (race == "stop") stop = node.StopAsync(TimeSpan.Zero, ct);
            else if (race == "cancel") caller.Cancel();
            else second = withdraw ? service.RemoveServiceAsync(stamp, ct) : service.ReplaceServiceAsync(other, stamp, ct);
            journal.Step("interruptReturned", new { caller.IsCancellationRequested, manifest.Reads });
        }

        // A full condition is checked even before a stopped node's mutable
        // state. A writer already in preparation reaches the commit check.
        RpcChangeCode? code = race == "cancel" ? null :
            race == "stop" && !remove && !(before && condition == "stamp")
                ? RpcChangeCode.InvalidState : RpcChangeCode.Conflict;
        Task Reject() => write.RejectAsync(code, caller.Token);
        if (before)
        {
            Interrupt();
            var reads = manifest.Reads;
            if (join)
                Check(ReferenceEquals(await write.PublishAsync(), service.LastChange), "Repeated withdrawal split the receipt.");
            else await Reject();
            if (condition == "stamp" || race == "cancel" || remove)
                Check(manifest.Reads == reads, "A pre-rejected write read the service manifest.");
        }
        else if (remove)
            await AtNodeChangeGate(node, Reject, Interrupt).WaitAsync(ct);
        else
            await manifest.AtStubAsync(node, Reject, () =>
            {
                manifest.CheckLatest(service, original, 1, removed: false);
                Check(assets.Usage.Operations == 1, "Replacement did not retain the current graph.");
                journal.Step("preparing", new { assets.Usage.Operations });
                Interrupt();
                if (stop != null) Check(!node.ProducersDrained.IsCompleted, "Stop lost a preparing replacement.");
            }, ct);

        if (stop != null) await stop;
        journal.Step("interruptionObserved", new
        {
            node.State,
            caller.IsCancellationRequested,
            manifest.Reads,
            Stopped = stop?.IsCompletedSuccessfully
        });
        var winner = second.HasValue ? await second.Value : stop == null ? original : service.LastChange;
        journal.Receipt(second.HasValue ? "writerB" : "current", winner);
        journal.Drain("currentRetirement", winner.Retirement);
        var removed = stop != null || race == "writer" && withdraw;
        manifest.CheckLatest(service, winner, race == "cancel" ? 1 : 2, removed);
        manifest.CheckReceipt(service, original, 1);
        if (!removed) await manifest.CheckRouteAsync(service, race == "writer" ? other : old, ct);
        if (race != "cancel")
            Check(winner.Retirement is { RemainingCalls: 1, RemainingStreams: 0, ReferencesReleased: false },
                "The winner did not own the displaced call.");
        Check(ReferenceEquals(held.Instance, old) && old.Released == 0, "The old lease was released early.");
        await held.DisposeAsync();
        await winner.Retirement.WaitAsync(ct);
        CheckSingleRelease(winner);
        journal.Drain("released", winner.Retirement);
        await node.DisposeAsync().AsTask().WaitAsync(ct);
        offer.CheckOwnership(false);
        Check(old.Released == 1 && other.Released == 0 && assets.Usage == default, "A rejected write leaked a generation.");
        journal.Receipt("withdrawal", service.LastChange);
        journal.Step("after", new
        {
            node.State,
            service.Revision,
            assets.References,
            OldReleased = old.Released,
            OtherReleased = other.Released,
            offer.Activations,
            offer.Instance.Released
        });
    }

    private static void CheckSingleRelease(ChangeReceipt receipt)
        => Check(receipt.Retirement is { RemainingCalls: 0, RemainingStreams: 0, ReferencesReleased: true } &&
            receipt.Retirement.WhenReleased.IsCompletedSuccessfully, "Physical retirement is incomplete.");
}
