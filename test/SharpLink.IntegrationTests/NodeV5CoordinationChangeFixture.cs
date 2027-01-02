namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    private enum CoordinationOutcome { Staged, Weighted, Discarded, Promoted }

    // Each peer owns two activated singletons. Hold the leases independently of
    // the session so aborting the control exchange cannot end the drain window.
    private sealed class CoordinationSide(RpcRegistration owner, RolloutManifest manifest) : IAsyncDisposable
    {
        private readonly Dictionary<long, ServiceGeneration> _primary = owner.Primary;
        private readonly Dictionary<long, ServiceGeneration> _candidate = owner.Staged!;
        private readonly ChangeReceipt _stage = owner.LastChange;
        private RpcServiceCall<INodeV5Counter>? _first, _second;

        internal readonly RpcRollout Rollout = owner.Rollout!;
        internal SharpLinkNode Node => owner.Node;
        internal RpcChangeRevision Stamp => _stage.RevisionStamp;

        internal static async Task<CoordinationSide> StageAsync(SharpLinkNode node, RolloutManifest manifest,
            bool group, CancellationToken ct)
        {
            var exposure = Expose.On("api", "peer");
            RpcRegistration registration;
            if (group)
            {
                var services = await node.CreateServiceAsync(manifest.OwnerAssembly, exposure, ct);
                await services.StageServiceAsync(manifest.OwnerAssembly, services.RevisionStamp, ct);
                registration = services;
            }
            else
            {
                var service = await node.CreateServiceAsync<INodeV5Counter>(manifest.CreateCounter,
                    RpcLifetime.Singleton, exposure, ct);
                await service.StageServiceAsync(manifest.CreateCounter, RpcLifetime.Singleton, service.RevisionStamp, ct);
                registration = service;
            }
            Check(registration.Primary.Count == (group ? 2 : 1) && registration.Revision == 2,
                "Unexpected initial coordination inventory.");
            return new(registration, manifest);
        }

        internal async Task HoldAsync(CancellationToken ct)
        {
            _first = await HoldRolloutCall(Node, _primary[manifest.CounterId], ct);
            _second = await HoldRolloutCall(Node, _candidate[manifest.CounterId], ct);
        }

        internal void CheckOffer(RpcPromotionOffer offer)
        {
            Check(offer.OperationId != Guid.Empty && offer.PublisherEpoch == Stamp.PublisherEpoch &&
                offer.RegistrationId == Stamp.RegistrationId && offer.Revision == Stamp.Revision &&
                offer.Contracts.SequenceEqual(_candidate.Keys), "The proposal changed its target or revision.");
        }

        internal void CheckInventory(PromotionInventory inventory, Guid operation)
        {
            Check(inventory.Operation == operation && inventory.Epoch == Stamp.PublisherEpoch &&
                inventory.Registration == Stamp.RegistrationId && inventory.Revision == Stamp.Revision + 1 &&
                inventory.Contracts.SequenceEqual(_candidate.Keys) &&
                inventory.Generations.SequenceEqual(_candidate.Values.Select(item => item.Generation)),
                "Recovery did not retain the agreed publication.");
        }

        internal ChangeReceipt CheckDirectory(CoordinationOutcome outcome, bool removed = false)
        {
            bool promoted = outcome == CoordinationOutcome.Promoted;
            bool staged = outcome is CoordinationOutcome.Staged or CoordinationOutcome.Weighted;
            long revision = Stamp.Revision + (outcome == CoordinationOutcome.Staged ? 0 : 1) + (removed ? 1 : 0);
            var methods = Node.DiscoverGateway(owner, "api", null, out var catalog);
            var receipt = owner.LastChange;
            ChangeJournal.Current?.Step("directory", new
            {
                owner.RegistrationId,
                catalog,
                owner.Revision,
                rollout = Rollout.Revision,
                primary = owner.Primary.Count,
                staged = owner.Staged?.Count,
                methods = methods.Count,
                receipt.OperationId,
                withdrawn = owner.Removed != null
            });
            Check(catalog == revision && owner.RevisionStamp == receipt.RevisionStamp &&
                Rollout.Revision == Stamp.Revision + (outcome == CoordinationOutcome.Weighted ? 1 : 0),
                "The owner, catalog and rollout disagree about the publication.");
            CheckRolloutReceipt(owner, receipt, revision, _primary.Keys, immediate: staged && !removed);
            if (removed)
                Check(ReferenceEquals(owner.Removed, receipt) && methods.Count == 0 && owner.Primary.Count == 0 &&
                    owner.Staged == null && owner.Rollout == null, "Withdrawal left part of the publication visible.");
            else
            {
                var active = promoted ? _candidate : _primary;
                Check(owner.Removed == null && owner.Primary == active && owner.Staged == (staged ? _candidate : null) &&
                    owner.Rollout == (staged ? Rollout : null) && methods.Count == active.Values.Sum(s => s.Contract.Methods.Count) &&
                    (!staged || owner.Weight == (outcome == CoordinationOutcome.Weighted ? 100 : 0)),
                    "The registration changed outside the winning transaction.");
                foreach (var (id, generation) in active)
                {
                    ChangeJournal.Current?.Step("generation", new
                    {
                        owner.RegistrationId,
                        contract = id,
                        primary = owner.Primary[id].Generation,
                        candidate = owner.Staged?[id].Generation
                    });
                    Check(owner.GetPrimaryGeneration(id) == new RpcGenerationId(Stamp.PublisherEpoch,
                        Stamp.RegistrationId, generation.Generation), "The wrong generation became primary.");
                    if (staged)
                        Check(Rollout.GetCandidateGeneration(id) == new RpcGenerationId(Stamp.PublisherEpoch,
                            Stamp.RegistrationId, _candidate[id].Generation), "The staged generation was replaced.");
                }
            }
            if (removed || !staged)
                Check(receipt.Retirement is { RemainingStreams: 0, ReferencesReleased: false } &&
                    receipt.Retirement.RemainingCalls == (removed && staged ? 2 : 1) &&
                    !receipt.Retirement.WhenReleased.IsCompleted, "The retirement lost a held lease.");
            ChangeJournal.Current?.Drain("directoryDrain", receipt.Retirement);
            return receipt;
        }

        internal async Task FinishAsync(CoordinationOutcome outcome, ChangeReceipt? change, bool stopped,
            CancellationToken ct)
        {
            var firstCall = _first!;
            var secondCall = _second!;
            var current = CheckDirectory(outcome, stopped);
            if (!stopped)
            {
                Check(ReferenceEquals(current, change ?? _stage), "Publication replaced the expected receipt.");
                await using var active = await HoldRolloutCall(Node, owner.Primary[manifest.CounterId], ct);
                Check(ReferenceEquals(active.Instance, outcome == CoordinationOutcome.Promoted ? secondCall.Instance : firstCall.Instance),
                    "New calls failed to reach the published generation.");
            }
            var first = (Counter)firstCall.Instance;
            var second = (Counter)secondCall.Instance;
            Check(first.Released == 0 && second.Released == 0 && await first.Add(40, ct) == 41 &&
                await second.Add(40, ct) == 42 && manifest.Activations == 2, "A held singleton changed or was released early.");
            if (outcome is CoordinationOutcome.Promoted or CoordinationOutcome.Discarded)
            {
                var promote = outcome == CoordinationOutcome.Promoted;
                var retirement = change!.Retirement;
                await CheckRolloutObservers(retirement, promote ? first : second, ct);
                await (promote ? firstCall : secondCall).DisposeAsync();
                await retirement.WaitAsync(ct);
                ChangeJournal.Current?.Drain("generationReleased", retirement);
                ChangeJournal.Current?.Step("singletons", new { owner.RegistrationId, primary = first.Released, candidate = second.Released });
                Check(await retirement.DrainAsync(TimeSpan.Zero, ct) && first.Released == (promote ? 1 : 0) &&
                    second.Released == (promote ? 0 : 1), "The wrong singleton was retired.");
            }

            var withdrawal = await owner.RemoveServiceAsync(owner.RevisionStamp, ct);
            ChangeJournal.Current?.Receipt("withdrawal", withdrawal);
            Check(ReferenceEquals(withdrawal, CheckDirectory(outcome, removed: true)) &&
                (!stopped || ReferenceEquals(current, withdrawal)), "Cleanup repeated the withdrawal.");
            await firstCall.DisposeAsync();
            await secondCall.DisposeAsync();
            await withdrawal.Retirement.WaitAsync(ct);
            ChangeJournal.Current?.Drain("released", withdrawal.Retirement);
            ChangeJournal.Current?.Step("resources", new
            {
                owner.RegistrationId,
                primary = first.Released,
                candidate = second.Released,
                manifest.Activations,
                retained = _primary.Values.Concat(_candidate.Values).Count(g => g.Assets.Usage.Services != 0)
            });
            CheckRolloutReceipt(owner, _stage, 2, _primary.Keys, immediate: true);
            if (change != null) CheckRolloutReceipt(owner, change, 3, _primary.Keys, immediate: true);
            CheckRolloutReceipt(owner, withdrawal, change == null ? 3 : 4, _primary.Keys, immediate: true);
            Check(first.Released == 1 && second.Released == 1 && _primary.Values.Concat(_candidate.Values).All(g =>
                g.Drain.Completion.Task.IsCompletedSuccessfully && g.Assets.Usage.Services == 0),
                "The registration did not release both generations exactly once.");
        }

        public async ValueTask DisposeAsync()
        {
            if (_first != null) await _first.DisposeAsync();
            if (_second != null) await _second.DisposeAsync();
            await owner.DisposeAsync();
        }
    }
}
