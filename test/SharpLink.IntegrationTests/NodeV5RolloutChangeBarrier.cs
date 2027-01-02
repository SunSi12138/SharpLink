namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    private sealed class RolloutChangeBarrier(RpcRegistration owner, RolloutManifest manifest,
        string operation, string phase, string interruption, string condition, bool tryWrite)
    {
        private readonly ChangeReceipt _prior = owner.LastChange;
        private readonly Dictionary<long, ServiceGeneration> _primary = owner.Primary;
        private readonly Dictionary<long, ServiceGeneration>? _originalCandidate = owner.Staged;
        private readonly RpcRollout? _originalHandle = owner.Rollout;
        private readonly RpcRolloutHealthPolicy _policy = new(3, 75);
        private ChangeReceipt? _published, _other;
        private RpcRollout? _newHandle;
        private Dictionary<long, ServiceGeneration>? _newCandidate;
        private Task? _shutdown;

        internal readonly Counter Borrowed = new(2);
        private bool Early => phase is "before" or "comparing" or "gate";
        private bool OtherCommitted => Early && interruption == "writer";
        // With no supplied condition, a write *starting* after a weight update
        // reads its new revision. Once at the gate it must keep the old one.
        internal bool Committed => !Early || (OtherCommitted && phase == "before" &&
            condition == "implicit" && _originalHandle != null);
        internal long LastRevision => _prior.Revision + (OtherCommitted ? 1 : 0) + (Committed ? 1 : 0);
        internal Retirement? Retired => operation is "promote" or "discard" ? _published?.Retirement : null;

        internal async Task Run(CancellationTokenSource caller, CancellationToken guard)
        {
            var stamp = _prior.RevisionStamp;
            long? number = condition == "number" ? stamp.Revision : null;
            var token = caller.Token;
            var assembly = manifest.OwnerAssembly;
            if (owner is RpcServiceGroup group && operation == "assembly")
                await Write(caller,
                    () => condition == "stamp" ? group.StageServiceAsync(assembly, stamp, token)
                        : group.StageServiceAsync(assembly, number, token),
                    () => condition == "stamp" ? group.TryStageServiceAsync(assembly, stamp, token)
                        : group.TryStageServiceAsync(assembly, number, token),
                    () => group.TryStageServiceAsync(assembly, stamp, guard));
            else if (owner is RpcService<INodeV5Counter> service && _originalHandle == null)
            {
                const RpcLifetime lifetime = RpcLifetime.Singleton;
                ValueTask<ChangeResult<RpcRollout>> Compete()
                    => service.TryStageServiceAsync(manifest.CreateCounter, lifetime, stamp, guard);
                if (operation == "instance")
                    await Write(caller,
                        () => condition == "stamp" ? service.StageServiceAsync(Borrowed, stamp, token)
                            : service.StageServiceAsync(Borrowed, number, token),
                        () => condition == "stamp" ? service.TryStageServiceAsync(Borrowed, stamp, token)
                            : service.TryStageServiceAsync(Borrowed, number, token), Compete);
                else
                    await Write(caller,
                        () => condition == "stamp" ? service.StageServiceAsync(manifest.CreateCounter, lifetime, stamp, token)
                            : service.StageServiceAsync(manifest.CreateCounter, lifetime, number, token),
                        () => condition == "stamp" ? service.TryStageServiceAsync(manifest.CreateCounter, lifetime, stamp, token)
                            : service.TryStageServiceAsync(manifest.CreateCounter, lifetime, number, token), Compete);
            }
            else
            {
                var rollout = _originalHandle!;
                await Write(caller, () => operation switch
                {
                    "weight" => condition == "stamp" ? rollout.SetWeightAsync(70, stamp, token)
                        : rollout.SetWeightAsync(70, number, token),
                    "health" => condition == "stamp" ? rollout.UpdateHealthAsync(_policy, stamp, token)
                        : rollout.UpdateHealthAsync(_policy, number, token),
                    "promote" => condition == "stamp" ? rollout.PromoteAsync(stamp, token)
                        : rollout.PromoteAsync(number, token),
                    "discard" => condition == "stamp" ? rollout.DiscardAsync(stamp, token)
                        : rollout.DiscardAsync(number, token),
                    _ => throw new ArgumentOutOfRangeException(nameof(operation))
                }, () => operation switch
                {
                    "weight" => condition == "stamp" ? rollout.TrySetWeightAsync(70, stamp, token)
                        : rollout.TrySetWeightAsync(70, number, token),
                    "health" => condition == "stamp" ? rollout.TryUpdateHealthAsync(_policy, stamp, token)
                        : rollout.TryUpdateHealthAsync(_policy, number, token),
                    "promote" => condition == "stamp" ? rollout.TryPromoteAsync(stamp, token)
                        : rollout.TryPromoteAsync(number, token),
                    "discard" => condition == "stamp" ? rollout.TryDiscardAsync(stamp, token)
                        : rollout.TryDiscardAsync(number, token),
                    _ => throw new ArgumentOutOfRangeException(nameof(operation))
                }, () => rollout.TrySetWeightAsync(23, stamp, guard));
            }

            if (_shutdown != null)
            {
                await owner.Node.StopAsync(TimeSpan.Zero, guard);
                ChangeJournal.Current?.Step("stop", new { owner.Node.State, _shutdown.IsCompleted });
                Check(!_shutdown.IsCompleted && owner.Removed == owner.LastChange && owner.Revision == LastRevision + 1 &&
                    owner.Primary.Count == 0 && owner.Staged == null && owner.Rollout == null,
                    "Stop lost a held generation or did not publish a separate withdrawal.");
                CheckRolloutReceipt(owner, owner.LastChange, LastRevision + 1, _primary.Keys, immediate: false);
                CheckCatalog(LastRevision + 1, removed: true);
            }
            else CheckCurrent(Committed, OtherCommitted);
            CheckHistory();
        }

        private async Task Write<T>(CancellationTokenSource caller, Func<ValueTask<T>> direct,
            Func<ValueTask<ChangeResult<T>>> attempt, Func<ValueTask<ChangeResult<T>>> compete) where T : class
        {
            var node = owner.Node;
            var journal = ChangeJournal.Current;
            ValueTask<ChangeResult<T>> competitor = default;
            var injected = false;
            void Interrupt()
            {
                Check(!injected, "The same barrier fired twice.");
                injected = true;
                if (phase == "comparing")
                    Check(!NodeChangeGate(node).IsHeldByCurrentThread && !node.ProducersDrained.IsCompleted &&
                        _primary.Values.First().Assets.Usage.Services == 2 * _primary.Count,
                        "The compatible candidate was not fully retained outside the node gate.");
                CheckCurrent(!Early, other: false);
                if (phase != "gate")
                {
                    journal?.Receipt("atBarrier", owner.LastChange);
                    journal?.Drain("atBarrierRetirement", owner.LastChange.Retirement);
                    journal?.Step("atBarrierPolicy", new
                    {
                        owner.Weight,
                        Window = owner.Rollout?.Policy?.WindowSize,
                        FailurePercent = owner.Rollout?.Policy?.FailurePercent
                    });
                }
                journal?.Step("interrupt", new { phase, interruption, manifest.Reads });
                switch (interruption)
                {
                    case "stop":
                        _shutdown = Task.WhenAll(node.StopAsync(TimeSpan.Zero), node.DisposeAsync().AsTask());
                        break;
                    case "writer":
                        var reads = manifest.Reads;
                        competitor = compete();
                        if (Early) CheckCurrent(published: false, other: true);
                        else Check(manifest.Reads == reads, "The stale competitor read the manifest.");
                        break;
                    case "cancel":
                        caller.Cancel();
                        break;
                }
                journal?.Step("interruptReturned", new { caller.IsCancellationRequested, manifest.Reads });
            }

            ValueTask<TResult> Start<TResult>(Func<ValueTask<TResult>> invoke)
                => phase == "gate" ? AtNodeChangeGate(node, invoke, Interrupt) : invoke();

            Task BeforeRead()
            {
                Interrupt();
                return Task.CompletedTask;
            }

            if (phase == "before") Interrupt();
            if (phase == "comparing") manifest.Comparing = Interrupt;
            var beforeReads = manifest.Reads;
            var write = new ChangeWrite<T>(tryWrite, () => Start(direct), () => Start(attempt));
            if (Committed)
            {
                var result = await write.PublishAsync(phase == "published" ? BeforeRead : null);
                if (phase is "immediate" or "draining") Interrupt();
                if (Early) CheckCurrent(published: true, other: true);
                Check(ReferenceEquals(result, _originalHandle == null ? _newHandle : _published),
                    "The caller received a different handle or receipt.");
                journal?.Receipt("writerA", _published);
            }
            else
            {
                // A withdrawal advances the owner, but leaves a detached rollout
                // frozen. Only the former fails the stamp check before node entry.
                RpcChangeCode? code = interruption switch
                {
                    "cancel" => null,
                    "stop" when phase == "before" && condition == "stamp" && _originalHandle == null => RpcChangeCode.Conflict,
                    "stop" => RpcChangeCode.InvalidState,
                    "writer" when phase == "before" && condition == "implicit" && _originalHandle == null
                        => RpcChangeCode.RolloutInProgress,
                    _ => RpcChangeCode.Conflict
                };
                await write.RejectAsync(code, caller.Token);
            }

            Check(injected && caller.IsCancellationRequested == (interruption == "cancel"),
                "The intended event did not occur at the write barrier.");
            if (phase == "before" && (condition == "stamp" || interruption == "cancel"))
                Check(beforeReads == manifest.Reads, "An invalid condition or cancellation reached preparation.");
            if (interruption == "writer")
            {
                var result = await competitor;
                journal?.Step("writerB", new { result.Succeeded, Code = result.Code?.ToString() });
                if (result.Value is RpcRollout staged) journal?.Stamp("writerBHandle", staged.RevisionStamp);
                if (OtherCommitted)
                {
                    Check(result.Succeeded && ReferenceEquals(result.Value, _originalHandle == null ? _newHandle : _other),
                        "The earlier writer did not receive its publication.");
                    journal?.Receipt("writerBReceipt", _other);
                }
                else
                    Check(result.Code == RpcChangeCode.Conflict && result.Value == null,
                        "An old condition allowed a second publication.");
            }
        }

        private void CheckCurrent(bool published, bool other)
        {
            var revision = _prior.Revision + (published ? 1 : 0) + (other ? 1 : 0);
            var terminal = published && operation is ("promote" or "discard");
            var primary = published && operation == "promote" ? _originalCandidate! : _primary;
            if (published) _published ??= owner.LastChange;
            else if (other) _other ??= owner.LastChange;
            if (_originalHandle == null && (published || other))
            {
                _newHandle ??= owner.Rollout;
                _newCandidate ??= owner.Staged;
                Check(_newHandle != null && _newCandidate?.Count == primary.Count,
                    "Staging did not publish the entire candidate.");
            }

            var expected = published ? _published : other ? _other : _prior;
            var rollout = terminal ? null : _originalHandle ?? _newHandle;
            var candidate = terminal ? null : _originalCandidate ?? _newCandidate;
            Check(ReferenceEquals(expected, owner.LastChange) && owner.Revision == revision &&
                owner.LastChange.RevisionStamp == owner.RevisionStamp && owner.Primary == primary &&
                owner.Staged == candidate && owner.Rollout == rollout && owner.Removed == null,
                "The directory or publication no longer matches the winning write.");
            foreach (var (id, service) in primary)
            {
                Check(owner.GetPrimaryGeneration(id) == new RpcGenerationId(owner.Node.PublisherEpoch,
                    owner.RegistrationId, service.Generation), "A contract was routed to the wrong primary.");
                if (rollout != null)
                    Check(candidate != null && rollout.RevisionStamp == owner.RevisionStamp && rollout.GetCandidateGeneration(id) ==
                        new RpcGenerationId(owner.Node.PublisherEpoch, owner.RegistrationId, candidate[id].Generation) &&
                        candidate[id].Generation != service.Generation, "The rollout points at a different generation.");
            }
            if (rollout != null)
                Check(owner.Weight == (published && operation == "weight" ? 70 : other && _originalHandle != null ? 23 : 0) &&
                    rollout.Policy == (published && operation == "health" ? _policy : null),
                    "The live candidate has the wrong weight or health policy.");
            if (terminal)
                Check(Retired is { RemainingCalls: 1, RemainingStreams: 0, ReferencesReleased: false },
                    "A terminal change failed to keep the displaced call.");
            CheckRolloutReceipt(owner, owner.LastChange, revision, primary.Keys, immediate: !terminal);
            CheckCatalog(revision, removed: false);
        }

        private void CheckCatalog(long revision, bool removed)
        {
            var methods = owner.Node.DiscoverGateway(owner, "api", null, out var current);
            Check(current == revision && methods.Count == (removed ? 0 : _primary.Values.Sum(s => s.Contract.Methods.Count)),
                "Catalog revision or visible contract membership diverged from the publication.");
        }

        internal async Task FinishShutdown(CancellationToken token)
        {
            if (_shutdown != null) await _shutdown.WaitAsync(token);
            else await owner.Node.DisposeAsync().AsTask().WaitAsync(token);
            CheckHistory();
            var staged = _originalCandidate ?? _newCandidate;
            if (staged != null)
                foreach (var (contract, generation) in staged)
                    ChangeJournal.Current?.Step("stagedCleanup", new
                    {
                        contract,
                        generation.Generation,
                        generation.Assets.References,
                        generation.Drain.Completion.Task.IsCompletedSuccessfully
                    });
            Check(staged == null || staged.Values.All(g =>
                g.Assets.Usage == default && g.Drain.Completion.Task.IsCompletedSuccessfully),
                "The node completed disposal with a candidate still retained.");
        }

        private void CheckHistory()
        {
            CheckRolloutReceipt(owner, _prior, _prior.Revision, _primary.Keys, immediate: true);
            if (_other != null) CheckRolloutReceipt(owner, _other, _prior.Revision + 1, _primary.Keys, immediate: true);
            if (_published != null)
                CheckRolloutReceipt(owner, _published, LastRevision, _primary.Keys, immediate: Retired == null);
            var handle = _originalHandle ?? _newHandle;
            if (handle == null) return;
            ChangeJournal.Current?.Stamp("rolloutHandle", handle.RevisionStamp);
            Check(handle.RevisionStamp == new RpcChangeRevision(owner.Node.PublisherEpoch,
                owner.RegistrationId, LastRevision - (Retired == null ? 0 : 1)),
                "An inactive rollout followed a terminal change or withdrawal.");
            if (owner.Rollout != handle)
            {
                try { handle.GetCandidateGeneration(manifest.CounterId); }
                catch (RpcChangeException error) when (error.Code == RpcChangeCode.Conflict) { return; }
                throw new InvalidOperationException("A retired rollout still resolved a candidate.");
            }
        }
    }
}
