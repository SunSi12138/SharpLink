using CounterService = SharpLink.RpcService<SharpLink.IntegrationTests.INodeV5Counter>;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test, MatrixDataSource]
    public async Task SingleServiceChangeKeepsTheCommittedReceipt(
        [Matrix("instance", "factory", "remove")] string operation, [Matrix(false, true)] bool useTry,
        [Matrix("stamp", "number", "implicit")] string condition, [Matrix("published", "draining")] string phase,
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
        var candidate = new Counter(2);
        var offer = new SingleOffer(node, operation == "factory", 3);
        var rival = new SingleOffer(node, operation == "factory", 4);
        var remove = operation == "remove";
        var service = await node.CreateServiceAsync<INodeV5Counter>(_ => old, RpcLifetime.Singleton, Expose.On("api"), ct);
        await using var held = await service.AcquireGatewayAsync("api", manifest.Count, new("primary", null), ct);
        await using var staged = remove ? await HoldSingleCandidateAsync(service, candidate, manifest, ct) : null;
        var initial = service.LastChange;
        var stamp = service.RevisionStamp;
        var revision = stamp.Revision + 1;
        var write = remove ? SingleRemoval(service, condition, stamp, useTry, caller.Token)
            : offer.Replace(service, condition, stamp, useTry, caller.Token);
        ChangeReceipt? observed = null;
        journal.Stamp("before", stamp);
        journal.Receipt("original", initial);

        async Task InterruptAsync()
        {
            observed = service.LastChange;
            manifest.CheckLatest(service, observed, revision, remove);
            Check(observed.Retirement.RemainingCalls == (remove ? 2 : 1) &&
                observed.Retirement.RemainingStreams == 1 && !observed.Retirement.WhenReleased.IsCompleted,
                "The displaced generations were not in the original retirement.");
            journal.Receipt("published", observed);
            journal.Drain("held", observed.Retirement);
            journal.Step("interrupt", new { phase, race, manifest.Reads });
            if (race == "stop") await node.StopAsync(TimeSpan.Zero, ct);
            else if (race == "cancel") caller.Cancel();
            else
            {
                // B must retain the old condition even if A omitted it.
                var stale = condition == "implicit" ? "stamp" : condition;
                var other = remove ? SingleRemoval(service, stale, stamp, useTry, ct)
                    : rival.Replace(service, stale, stamp, useTry, ct);
                var reads = manifest.Reads;
                await other.RejectAsync(RpcChangeCode.Conflict, ct);
                if (stale == "stamp") Check(reads == manifest.Reads, "A stale condition loaded the manifest.");
            }
        }

        var receipt = await write.PublishAsync(phase == "published" ? InterruptAsync : null);
        if (phase == "draining")
        {
            if (!remove) await manifest.CheckRouteAsync(service, offer.Instance, ct);
            await InterruptAsync();
        }

        journal.Step("interruptionObserved", new { node.State, caller.IsCancellationRequested, manifest.Reads });
        journal.Receipt("writerA", receipt);
        Check(ReferenceEquals(receipt, observed), "The writer returned another operation's receipt.");
        manifest.CheckReceipt(service, initial, stamp.Revision);
        manifest.CheckReceipt(service, receipt, revision);
        var stopped = race == "stop";
        if (stopped && !remove)
        {
            var withdrawal = service.LastChange;
            Check(withdrawal.OperationId != receipt.OperationId && !ReferenceEquals(withdrawal.Retirement, receipt.Retirement),
                "Stop overwrote the replacement retirement.");
            manifest.CheckLatest(service, withdrawal, revision + 1, removed: true);
            await withdrawal.Retirement.WaitAsync(ct);
            CheckSingleRelease(withdrawal);
            journal.Receipt("stopWithdrawal", withdrawal);
            journal.Drain("stopReleased", withdrawal.Retirement);
        }
        else manifest.CheckLatest(service, receipt, revision, remove);
        if (remove || stopped)
            Check(ReferenceEquals(service.LastChange, await service.RemoveServiceAsync(service.RevisionStamp, ct)),
                "Withdrawal did not join the original cleanup.");
        else await manifest.CheckRouteAsync(service, offer.Instance, ct);

        var cleanup = stopped ? node.DisposeAsync().AsTask() : remove ? service.DisposeAsync().AsTask() : null;
        var retirement = receipt.Retirement;
        await CancelChangeObserversAsync(retirement, ct);
        journal.Drain("observersCanceled", retirement);
        Check(cleanup?.IsCompleted != true && !retirement.WhenReleased.IsCompleted &&
            retirement.RemainingCalls == (remove ? 2 : 1) && retirement.RemainingStreams == 1 &&
            ReferenceEquals(held.Instance, old) && old.Released == 0 && candidate.Released == 0,
            "Interruption or observer cancellation released an active call.");
        if (staged != null)
        {
            Check(ReferenceEquals(staged.Instance, candidate), "The staged lease changed generation.");
            await staged.DisposeAsync();
            journal.Drain("stagedReturned", retirement);
            Check(retirement.RemainingCalls == 1 && retirement.RemainingStreams == 1 && !retirement.WhenReleased.IsCompleted,
                "Releasing the staged lease released the primary too.");
        }
        await held.DisposeAsync();
        await retirement.WaitAsync(ct);
        Check(await retirement.DrainAsync(TimeSpan.Zero, ct), "A later observer could not see release.");
        if (cleanup != null) await cleanup.WaitAsync(ct);
        CheckSingleRelease(receipt);
        await node.DisposeAsync().AsTask().WaitAsync(ct);
        journal.Drain("released", retirement);
        manifest.CheckReceipt(service, receipt, revision);
        Check(old.Released == 1 && candidate.Released == (remove ? 1 : 0) && assets.Usage == default,
            "Service withdrawal lost or duplicated a release.");
        offer.CheckOwnership(!remove && (!stopped || phase == "draining"));
        rival.CheckOwnership(false);
        journal.Receipt("finalWithdrawal", service.LastChange);
        journal.Step("after", new
        {
            node.State,
            service.Revision,
            assets.References,
            OldReleased = old.Released,
            CandidateReleased = candidate.Released,
            offer.Activations,
            offer.Instance.Released,
            RivalActivations = rival.Activations,
            RivalReleased = rival.Instance.Released
        });
    }

    [Test, MatrixDataSource]
    public async Task SingleServiceDisposalJoinsOneWithdrawal(
        [Matrix("before", "prepared", "published", "draining")] string phase, [Matrix("stop", "writer")] string race)
    {
        using var journal = new ChangeJournal();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        var manifest = new SingleChangeManifest();
        var node = manifest.Build();
        await using var nodeCleanup = new ChangeCleanup(node);
        await using var module = await node.ImportModuleAsync(manifest.OwnerAssembly, ct);
        var assets = module.Assets!;
        await node.StartAsync(ct);
        var old = new SingleCleanup(node, ct);
        var candidate = new Counter(2);
        var service = await node.CreateServiceAsync<INodeV5Counter>(_ => old, RpcLifetime.Singleton, Expose.On("api"), ct);
        await using var held = await service.AcquireGatewayAsync("api", manifest.Count, new("primary", null), ct);
        await using var staged = await HoldSingleCandidateAsync(service, candidate, manifest, ct);
        var stamp = service.RevisionStamp;
        Task? stop = null;
        ValueTask<ChangeResult<ChangeReceipt>>? second = null;
        journal.Stamp("before", stamp);
        journal.Receipt("original", service.LastChange);

        void Interrupt()
        {
            journal.Step("interrupt", new { phase, race });
            if (race == "stop") stop = node.StopAsync(TimeSpan.Zero, ct);
            else second = service.TryRemoveServiceAsync(stamp, ct);
            journal.Step("interruptReturned");
        }

        if (phase == "before") Interrupt();
        journal.Step("disposeRequested");
        var pending = phase == "prepared" ? AtNodeChangeGate(node, service.DisposeAsync, Interrupt) : service.DisposeAsync();
        journal.Step("disposeReturned");
        if (phase == "published") Interrupt();
        var disposing = pending.AsTask();
        var receipt = service.LastChange;
        journal.Receipt("withdrawal", receipt);
        journal.Drain("held", receipt.Retirement);
        manifest.CheckLatest(service, receipt, stamp.Revision + 1, removed: true);
        Check(receipt.Retirement is { RemainingCalls: 2, RemainingStreams: 1, ReferencesReleased: false } &&
            !disposing.IsCompleted, "Disposal did not join both generations.");
        var repeated = service.DisposeAsync().AsTask();
        await staged.DisposeAsync();
        journal.Drain("stagedReturned", receipt.Retirement);
        if (phase == "draining") Interrupt();
        if (stop != null)
        {
            await stop;
            journal.Step("stop", new { node.State, stop.IsCompletedSuccessfully });
        }
        if (second.HasValue)
        {
            var result = await second.Value;
            journal.Step("writerB", new { result.Succeeded, Code = result.Code?.ToString() });
            journal.Receipt("writerBReceipt", result.Value);
            if (phase is "before" or "prepared")
                Check(result.Succeeded && ReferenceEquals(receipt, result.Value), "Disposal split an existing withdrawal.");
            else
                Check(result.Value == null && result.Code == RpcChangeCode.Conflict, "A stale removal won after disposal.");
        }
        Check(ReferenceEquals(await service.RemoveServiceAsync(receipt.RevisionStamp, ct), receipt),
            "Explicit withdrawal did not join disposal.");
        var shutdown = stop == null ? null : node.DisposeAsync().AsTask();
        await CancelChangeObserversAsync(receipt.Retirement, ct);
        Check(!disposing.IsCompleted && !repeated.IsCompleted && shutdown?.IsCompleted != true &&
            receipt.Retirement is { RemainingCalls: 1, RemainingStreams: 1, ReferencesReleased: false } &&
            ReferenceEquals(held.Instance, old) && old.Released == 0, "One disposer abandoned its physical tail.");
        await held.DisposeAsync();
        try
        {
            await old.Cleaning.Task.WaitAsync(ct);
            journal.Drain("cleaning", receipt.Retirement);
            journal.Step("disposers", new
            {
                disposing.IsCompleted,
                Repeated = repeated.IsCompleted,
                Shutdown = shutdown?.IsCompleted
            });
            Check(node.AdmissionSnapshot.Active == 0 && receipt.Retirement.RemainingCalls == 0 &&
                !receipt.Retirement.WhenReleased.IsCompleted && !disposing.IsCompleted && !repeated.IsCompleted &&
                shutdown?.IsCompleted != true, "A disposer treated the last lease as completed cleanup.");
            journal.Step("cleanup.resume");
        }
        finally { old.Resume.TrySetResult(); }
        await Task.WhenAll(disposing, repeated, receipt.Retirement.WhenReleased).WaitAsync(ct);
        await node.DisposeAsync().AsTask().WaitAsync(ct);
        manifest.CheckLatest(service, receipt, stamp.Revision + 1, removed: true);
        CheckSingleRelease(receipt);
        Check(old.Released == 1 && candidate.Released == 1 && assets.Usage == default, "Disposal did not clean up once.");
        journal.Drain("released", receipt.Retirement);
        journal.Step("after", new
        {
            node.State,
            service.Revision,
            assets.References,
            OldReleased = old.Released,
            CandidateReleased = candidate.Released,
            disposing.IsCompletedSuccessfully,
            Repeated = repeated.IsCompletedSuccessfully
        });
    }

    private sealed class SingleCleanup(SharpLinkNode node, CancellationToken ct) : HeldInbound, IAsyncDisposable
    {
        internal readonly TaskCompletionSource Cleaning = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Released;

        public async ValueTask DisposeAsync()
        {
            Check(!NodeChangeGate(node).IsHeldByCurrentThread, "Service cleanup ran under the node gate.");
            Cleaning.TrySetResult();
            await Resume.Task.WaitAsync(ct);
            Interlocked.Increment(ref Released);
        }
    }

    private static async Task<RpcServiceCall<INodeV5Counter>> HoldSingleCandidateAsync(CounterService service,
        Counter candidate, SingleChangeManifest manifest, CancellationToken ct)
    {
        var rollout = await service.StageServiceAsync(_ => candidate, RpcLifetime.Singleton, service.RevisionStamp, ct);
        await rollout.SetWeightAsync(100, rollout.RevisionStamp, ct);
        return await service.AcquireGatewayAsync("api", manifest.Add, new("candidate", null), ct);
    }
}
