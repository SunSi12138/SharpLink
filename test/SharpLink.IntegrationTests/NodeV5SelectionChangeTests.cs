namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test, MatrixDataSource]
    public async Task RolloutPolicyControlsDefaultAdmissionAtPublication(
        [Matrix(false, true)] bool group, [Matrix("weight", "health")] string operation,
        [Matrix("before", "gate", "published", "immediate")] string phase,
        [Matrix("stop", "writer", "cancel")] string interruption, [Matrix(false, true)] bool tryWrite)
    {
        using var journal = new ChangeJournal();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        using var caller = new CancellationTokenSource();
        var manifest = new RolloutManifest();
        await using var node = SharpLinkNode.CreateBuilder().Gateway("api").AllowAnonymous("api")
            .UseGeneratedManifests([manifest]).Build();
        var exposure = Expose.On("api");
        await using RpcRegistration owner = group
            ? await node.CreateServiceAsync(manifest.OwnerAssembly, exposure, ct)
            : await node.CreateServiceAsync<INodeV5Counter>(manifest.CreateCounter, RpcLifetime.Singleton, exposure, ct);
        await node.StartAsync(ct);
        var rollout = owner is RpcServiceGroup services
            ? await services.StageServiceAsync(manifest.OwnerAssembly, owner.RevisionStamp, ct)
            : await ((RpcService<INodeV5Counter>)owner).StageServiceAsync(manifest.CreateCounter,
                RpcLifetime.Singleton, owner.RevisionStamp, ct);
        var primary = owner.Primary;
        var staged = owner.Staged!;
        Check(primary.Count == (group ? 2 : 1) && staged.Count == primary.Count, "Unexpected rollout membership.");
        var id = manifest.CounterId;
        await using var first = await HoldRolloutCall(node, primary[id], ct);
        await using var second = await HoldRolloutCall(node, staged[id], ct);
        var current = (Counter)first.Instance;
        var candidate = (Counter)second.Instance;
        var probe = new SelectionProbe(owner, id, current, candidate, ct);
        await rollout.UpdateHealthAsync(new(1, 100), rollout.RevisionStamp, ct);
        var baseline = await rollout.SetWeightAsync(100, rollout.RevisionStamp, ct);
        journal.Receipt("before", baseline);
        await probe.Suspend();

        // Compete across the two policy fields with the same original stamp.
        // Cutting traffic to zero and resetting the health window yield
        // different routes from each other and from the suspended baseline.
        var stamp = baseline.RevisionStamp;
        var policy = new RpcRolloutHealthPolicy(2, 50);
        var weight = operation == "weight";
        var write = weight
            ? new ChangeWrite<ChangeReceipt>(tryWrite, () => rollout.SetWeightAsync(0, stamp, caller.Token),
                () => rollout.TrySetWeightAsync(0, stamp, caller.Token))
            : new ChangeWrite<ChangeReceipt>(tryWrite, () => rollout.UpdateHealthAsync(policy, stamp, caller.Token),
                () => rollout.TryUpdateHealthAsync(policy, stamp, caller.Token));
        var early = phase is "before" or "gate";
        Task? stop = null;
        ValueTask<ChangeResult<ChangeReceipt>> competitor = default;
        var observed = baseline;

        void Interrupt()
        {
            journal.Step("interrupt", new { phase, interruption });
            if (interruption == "stop") stop = node.StopAsync(TimeSpan.Zero, ct);
            else if (interruption == "cancel") caller.Cancel();
            else competitor = weight ? rollout.TryUpdateHealthAsync(policy, stamp, ct)
                : rollout.TrySetWeightAsync(0, stamp, ct);
        }

        async Task AfterCommit()
        {
            observed = owner.LastChange;
            journal.Receipt("published", observed);
            CheckRolloutReceipt(owner, observed, 5, primary.Keys, immediate: true);
            // Stop closes admission, so observe the published routes while
            // they are still available. For other events check after the race.
            if (interruption == "stop") await probe.CheckRoutes(operation);
            Interrupt();
        }

        if (early)
        {
            RpcChangeCode? code = interruption switch
            {
                "stop" => RpcChangeCode.InvalidState,
                "writer" => RpcChangeCode.Conflict,
                _ => null
            };
            Task Reject() => write.RejectAsync(code, caller.Token);
            if (phase == "gate") await AtNodeChangeGate(node, Reject, Interrupt).WaitAsync(ct);
            else
            {
                Interrupt();
                await Reject();
            }
        }
        else
        {
            var delivered = await write.PublishAsync(phase == "published" ? AfterCommit : null, synchronous: true);
            if (phase == "immediate") await AfterCommit();
            Check(ReferenceEquals(delivered, observed), "The caller lost the committed policy receipt.");
        }

        string? winner = early ? null : operation;
        if (interruption == "writer")
        {
            var result = await competitor;
            journal.Step("writerB", new { result.Succeeded, result.Code });
            if (early)
            {
                Check(result.Succeeded && result.Code == null, "The first policy writer was rejected.");
                observed = result.Value!;
                journal.Receipt("committedB", observed);
                winner = weight ? "health" : "weight";
            }
            else Check(result.Code == RpcChangeCode.Conflict && result.Value == null, "Both policy writers committed.");
        }
        if (stop != null)
        {
            await stop;
            journal.Receipt("stopWithdrawal", owner.LastChange);
            await probe.CheckClosed();
            Check(ReferenceEquals(owner.Removed, owner.LastChange), "Stop did not withdraw the registration.");
        }
        else
        {
            Check(ReferenceEquals(owner.LastChange, observed) && owner.Primary == primary &&
                owner.Staged == staged && owner.Rollout == rollout, "A policy update replaced the service.");
            await probe.CheckRoutes(winner);
        }

        journal.Receipt("retained", observed);
        journal.Step("policy", new
        {
            winner,
            caller.IsCancellationRequested,
            rollout.Revision,
            manifest.Activations,
            primary = current.Released,
            candidate = candidate.Released
        });
        var revision = winner == null ? 4 : 5;
        Check(caller.IsCancellationRequested == (interruption == "cancel") &&
            rollout.RevisionStamp == observed.RevisionStamp && manifest.Activations == 2 &&
            current.Released == 0 && candidate.Released == 0 &&
            await first.Instance.Add(40, ct) == 41 && await second.Instance.Add(40, ct) == 42,
            "An interruption changed the rollout identity or a pinned call.");
        CheckRolloutReceipt(owner, observed, revision, primary.Keys, immediate: true);
        var removed = await owner.RemoveServiceAsync(owner.RevisionStamp, ct);
        CheckRolloutReceipt(owner, removed, revision + 1, primary.Keys, immediate: false);
        Check(ReferenceEquals(owner.Removed, removed) &&
            removed.Retirement is { RemainingCalls: 2, RemainingStreams: 0, ReferencesReleased: false },
            "The two pinned calls did not belong to the independent withdrawal.");
        journal.Receipt("withdrawn", removed);
        await second.DisposeAsync();
        await first.DisposeAsync();
        await removed.Retirement.WaitAsync(ct);
        await node.DisposeAsync().AsTask().WaitAsync(ct);
        CheckRolloutReceipt(owner, baseline, 4, primary.Keys, immediate: true);
        CheckRolloutReceipt(owner, observed, revision, primary.Keys, immediate: true);
        journal.Receipt("released", removed);
        CheckSingleRelease(removed);
        journal.Step("after", new
        {
            node.State,
            owner.Revision,
            primary = current.Released,
            candidate = candidate.Released,
            graphsInUse = primary.Values.Concat(staged.Values).Count(g => g.Assets.References != 0)
        });
        Check(current.Released == 1 && candidate.Released == 1 &&
            primary.Values.Concat(staged.Values).All(g => g.Assets.Usage == default &&
                g.Drain.Completion.Task.IsCompletedSuccessfully), "A rollout activation or dependency leaked.");
    }
}
