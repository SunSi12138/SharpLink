namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test, MatrixDataSource]
    public Task StageServiceAtPublicationBarrier(
        [Matrix("instance", "factory", "assembly")] string source,
        [Matrix("before", "comparing", "published", "immediate")] string phase,
        [Matrix("stop", "writer", "cancel")] string interruption,
        [Matrix("stamp", "number", "implicit")] string condition, [Matrix(false, true)] bool tryWrite)
        => ExerciseRolloutChange(source == "assembly", source, phase, interruption, condition, tryWrite);

    [Test, MatrixDataSource]
    public Task RolloutPolicyAtPublicationBarrier([Matrix(false, true)] bool group,
        [Matrix("weight", "health")] string operation,
        [Matrix("before", "gate", "published", "immediate")] string phase,
        [Matrix("stop", "writer", "cancel")] string interruption,
        [Matrix("stamp", "number", "implicit")] string condition, [Matrix(false, true)] bool tryWrite)
        => ExerciseRolloutChange(group, operation, phase, interruption, condition, tryWrite);

    [Test, MatrixDataSource]
    public Task FinishRolloutAtPublicationBarrier([Matrix(false, true)] bool group,
        [Matrix("promote", "discard")] string operation,
        [Matrix("before", "gate", "published", "draining")] string phase,
        [Matrix("stop", "writer", "cancel")] string interruption,
        [Matrix("stamp", "number", "implicit")] string condition, [Matrix(false, true)] bool tryWrite)
        => ExerciseRolloutChange(group, operation, phase, interruption, condition, tryWrite);

    private static async Task ExerciseRolloutChange(bool group, string operation, string phase,
        string interruption, string condition, bool tryWrite)
    {
        using var journal = new ChangeJournal();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var caller = new CancellationTokenSource();
        var ct = guard.Token;
        var manifest = new RolloutManifest();
        var node = SharpLinkNode.CreateBuilder().Gateway("api").AllowAnonymous("api")
            .AllowDiscovery("api").UseGeneratedManifests([manifest]).Build();
        await using var nodeCleanup = new ChangeCleanup(node);
        var exposure = Expose.On("api");
        await using RpcRegistration owner = group
            ? await node.CreateServiceAsync(manifest.OwnerAssembly, exposure, ct)
            : await node.CreateServiceAsync<INodeV5Counter>(manifest.CreateCounter, RpcLifetime.Singleton, exposure, ct);
        await node.StartAsync(ct);
        var primary = owner.Primary;
        Check(primary.Count == (group ? 2 : 1), "Unexpected service set.");
        var staging = operation is "instance" or "factory" or "assembly";
        if (!staging)
        {
            if (owner is RpcServiceGroup services)
                await services.StageServiceAsync(manifest.OwnerAssembly, owner.RevisionStamp, ct);
            else
                await ((RpcService<INodeV5Counter>)owner).StageServiceAsync(manifest.CreateCounter,
                    RpcLifetime.Singleton, owner.RevisionStamp, ct);
        }

        var staged = owner.Staged;
        var counter = manifest.CounterId;
        await using var first = await HoldRolloutCall(node, primary[counter], ct);
        await using var second = staged == null ? null : await HoldRolloutCall(node, staged[counter], ct);
        var old = (Counter)first.Instance;
        var candidate = (Counter?)second?.Instance;
        var change = new RolloutChangeBarrier(owner, manifest, operation, phase, interruption, condition, tryWrite);
        journal.Stamp("before", owner.RevisionStamp);
        journal.Receipt("original", owner.LastChange);
        foreach (var (contract, generation) in primary)
            journal.Step("originalGeneration", new
            {
                contract,
                generation.Generation,
                Candidate = staged?[contract].Generation
            });

        await change.Run(caller, ct);
        journal.Receipt("current", owner.LastChange);
        journal.Drain("currentRetirement", owner.LastChange.Retirement);
        journal.Step("interruptionObserved", new
        {
            node.State,
            caller.IsCancellationRequested,
            manifest.Reads,
            manifest.Activations,
            Primary = owner.Primary.Count,
            Staged = owner.Staged?.Count,
            owner.Weight,
            Window = owner.Rollout?.Policy?.WindowSize,
            FailurePercent = owner.Rollout?.Policy?.FailurePercent
        });
        foreach (var (contract, generation) in owner.Primary)
            journal.Step("currentGeneration", new
            {
                contract,
                generation.Generation,
                Candidate = owner.Staged?[contract].Generation
            });

        // A refused preparation must not activate its factory. Staging itself has
        // no old resources to retire, even with a call pinned to the primary.
        Check(manifest.Activations == (staging ? 1 : 2) && old.Released == 0 && (candidate == null || candidate.Released == 0) &&
            await first.Instance.Add(40, ct) == 41 && (second == null || await second.Instance.Add(40, ct) == 42),
            "Publication activated a spare instance or redirected a held call.");
        if (staging && owner.Staged != null)
        {
            await using var selected = await HoldRolloutCall(node, owner.Staged[counter], ct);
            candidate = (Counter)selected.Instance;
            Check(await candidate.Add(40, ct) == 42 && candidate.Released == 0 &&
                ReferenceEquals(candidate, change.Borrowed) == (operation == "instance" && change.Committed),
                "The candidate did not originate from the winning writer.");
        }

        if (operation == "health" && owner.Rollout is { } live)
        {
            await using var sample = await HoldRolloutCall(node, staged![counter], ct);
            sample.CompleteHealth(null, ct, expired: false);
            Check(live.GetHealth("held", counter) == new RpcRolloutHealth(change.Committed ? 1 : 0, 0, false),
                "New calls did not observe the winning health policy.");
        }

        if (change.Retired is { } retirement)
        {
            if (owner.Removed == null)
            {
                var original = operation == "promote" ? primary : staged!;
                await ExpectAsync<SharpLinkException>(async () =>
                {
                    await using var unexpected = await HoldRolloutCall(node, original[counter], ct);
                }, e => e.Code == SharpLinkErrorCode.RouteRetired);
                await using var current = await HoldRolloutCall(node, owner.Primary[counter], ct);
                Check(ReferenceEquals(current.Instance, operation == "promote" ? candidate : old),
                    "A new call did not reach the surviving singleton.");
            }
            var displaced = operation == "promote" ? old : candidate!;
            await CheckRolloutObservers(retirement, displaced, ct);
            journal.Drain("observersCanceled", retirement);
            await (operation == "promote" ? first : second!).DisposeAsync();
            await retirement.WaitAsync(ct);
            journal.Drain("displacedReleased", retirement);
            Check(await retirement.DrainAsync(TimeSpan.Zero, ct) && displaced.Released == 1 &&
                retirement is { ReferencesReleased: true, RemainingCalls: 0, RemainingStreams: 0 } &&
                (operation == "promote" ? candidate : old)!.Released == 0,
                "Retirement released the wrong generation or failed to finish after lease return.");
        }

        var removed = await owner.RemoveServiceAsync(owner.RevisionStamp, ct);
        journal.Receipt("withdrawal", removed);
        journal.Drain("withdrawalHeld", removed.Retirement);
        Check(ReferenceEquals(removed, owner.LastChange) && ReferenceEquals(removed, owner.Removed) &&
            removed.Retirement.RemainingCalls == (second != null && change.Retired == null ? 2 : 1) &&
            !removed.Retirement.WhenReleased.IsCompleted, "Withdrawal did not retain exactly the remaining calls.");
        if (second != null) await second.DisposeAsync();
        await first.DisposeAsync();
        await removed.Retirement.WaitAsync(ct);
        await change.FinishShutdown(ct);
        CheckRolloutReceipt(owner, removed, change.LastRevision + 1, primary.Keys, immediate: true);
        Check(old.Released == 1 && change.Borrowed.Released == 0 &&
            (candidate == null || candidate.Released == (candidate == change.Borrowed ? 0 : 1)) &&
            primary.Values.All(g => g.Assets.Usage == default && g.Drain.Completion.Task.IsCompletedSuccessfully),
            "A prepared or published graph leaked, or service ownership changed.");
        journal.Drain("released", removed.Retirement);
        journal.Step("after", new
        {
            node.State,
            owner.Revision,
            manifest.Activations,
            OldReleased = old.Released,
            CandidateReleased = candidate?.Released,
            BorrowedReleased = change.Borrowed.Released,
            primary[counter].Assets.References,
            Drained = primary.Values.Count(g => g.Drain.Completion.Task.IsCompletedSuccessfully)
        });
    }
}
