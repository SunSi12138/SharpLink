using System.Reflection;

namespace SharpLink.Server;

internal readonly record struct PeerVersionOffer(ServerConnectionState Peer, WireVersionInitiator Initiator,
    Func<VersionCoordinationChange, CancellationToken, ValueTask<SharpLinkVersionDecision>>? DecideLocally)
{
    internal PeerVersionOffer(ServerConnectionState peer, WireVersionInitiator initiator,
        Func<VersionCoordinationChange, CancellationToken, ValueTask<bool>>? approveLocally)
        : this(peer, initiator, VersionCoordinationProjection.AdaptApproval(approveLocally)) { }
}
internal readonly record struct PeerVersionActivation(VersionCoordinationChange? Change, Guid ClientRegistration,
    WireVersionDeclineReason DeclineReason, bool ActivationSent, bool Terminated);
internal readonly record struct VersionCohortActivation(SharpLinkAssemblyReplacementResult Replacement,
    IReadOnlyList<PeerVersionActivation> Peers);
internal readonly record struct ServerVersionActivation(SharpLinkAssemblyReplacementResult Replacement,
    VersionCoordinationChange? Change, Guid PreparedClientRegistration, WireVersionDeclineReason DeclineReason);

internal sealed partial class SharpLinkServer
{
    private volatile VersionCoordinationPolicy _versionCoordinationMode;
    internal VersionCoordinationPolicy VersionCoordinationMode
    {
        get => _versionCoordinationMode;
        set => _versionCoordinationMode = value;
    }

    internal VersionObservationQueue ConfigureVersionObserverCore(
        Func<VersionNotice, CancellationToken, ValueTask> observer)
        => _versions.ConfigureVersionObserverCore(observer, _logger);

    internal async ValueTask<SharpLinkServerVersionChangeResult> ReplaceAssemblyCoordinatedAsync(
        Assembly oldAssembly, Assembly newAssembly, long contract, IReadOnlyList<SharpLinkVersionParticipant> participants,
        TimeSpan gracefulTimeout, Func<SharpLinkVersionChange, CancellationToken, ValueTask<SharpLinkVersionDecision>>? approveLocally,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(participants);
        ArgumentOutOfRangeException.ThrowIfLessThan(participants.Count, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(participants.Count, VersionApprovalScheduler.Capacity);
        cancellationToken.ThrowIfCancellationRequested();

        var selected = new SharpLinkVersionSession[participants.Count];
        var offers = new PeerVersionOffer[selected.Length];
        var approval = VersionCoordinationProjection.ToApproval(approveLocally);
        for (var i = 0; i < offers.Length; i++)
        {
            var participant = participants[i];
            selected[i] = participant.Session;
            offers[i] = new(RequireReadyVersionPeer(participant.Session),
                VersionCoordinationProjection.ToInitiator(participant.Initiator), approval);
        }
        var result = await StageVersionReplacementOnSessionsAsync(offers, oldAssembly, newAssembly, contract,
            gracefulTimeout, cancellationToken, publicPolicy: true).ConfigureAwait(false);
        var peers = new SharpLinkVersionPeerResult[selected.Length];
        for (var i = 0; i < peers.Length; i++)
        {
            var peer = result.Peers[i];
            peers[i] = new(selected[i], peer.Change is { } change ? VersionCoordinationProjection.ToChange(change) : null,
                VersionCoordinationProjection.ToDeclineReason(peer.DeclineReason),
                peer.ClientRegistration == Guid.Empty ? null : peer.ClientRegistration, peer.ActivationSent);
        }
        return new(result.Replacement, peers);
    }

    internal async Task<ServerVersionActivation> StageVersionReplacementAsync(
        ServerConnectionState peer,
        Assembly oldAssembly, Assembly newAssembly, long contract, WireVersionInitiator initiator,
        Func<VersionCoordinationChange, CancellationToken, ValueTask<bool>>? approveLocally,
        TimeSpan gracefulTimeout, CancellationToken cancellationToken)
    {
        var result = await StageVersionReplacementOnSessionsAsync([new(peer, initiator, approveLocally)],
            oldAssembly, newAssembly, contract, gracefulTimeout, cancellationToken).ConfigureAwait(false);
        var single = result.Peers[0];
        return new(result.Replacement, single.Change, single.ClientRegistration, single.DeclineReason);
    }

    internal async Task<VersionCohortActivation> StageVersionReplacementOnSessionsAsync(
        IReadOnlyList<PeerVersionOffer> offers, Assembly oldAssembly, Assembly newAssembly, long contract,
        TimeSpan gracefulTimeout, CancellationToken cancellationToken, bool publicPolicy = false)
    {
        ValidateReplacementInputs(oldAssembly, newAssembly, gracefulTimeout);
        ArgumentOutOfRangeException.ThrowIfLessThan(offers.Count, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(offers.Count, VersionApprovalScheduler.Capacity);
        cancellationToken.ThrowIfCancellationRequested();
        var mode = VersionCoordinationMode;
        if (publicPolicy && mode == VersionCoordinationPolicy.Disabled)
            throw new SharpLinkException(SharpLinkErrorCode.FailedPrecondition, "Local policy disabled version coordination.");
        var clock = _runtimeContext.TimeProvider;
        var controlDeadline = RpcDeadline.Create(VersionApprovalScheduler.ControlTimeout, clock);
        using var controlTimer = new CancellationTokenSource(controlDeadline.GetRemaining(clock), clock);
        using var controlBudget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, controlTimer.Token);
        var participants = new List<VersionCoordinationParticipant>(offers.Count);
        ServerVersionPreparation? preparation = null;
        var completed = false;
        try
        {
            var seen = new HashSet<ServerConnectionState>();
            foreach (var offer in offers)
            {
                var peer = offer.Peer;
                if (!seen.Add(peer))
                    throw new ArgumentException("A physical Session can participate only once.", nameof(offers));
                if (!_connectionRegistry.TryGetValue(peer.Session.Id, out var current) || !ReferenceEquals(current, peer))
                    throw new SharpLinkException(SharpLinkErrorCode.Unavailable, "The selected data Session is no longer a server peer.");
                var authority = ReadVersionSessionAuthority(peer);
                participants.Add(VersionCoordinationParticipant.Acquire(offer, authority, mode, _logger, controlDeadline,
                    controlBudget.Token, _versions, requirePolicyDeferral: publicPolicy));
            }
            // The application names the first peer as the commit authorizer.
            // The other selected data Sessions authorize only their own resume.
            preparation = new(participants, seen, _connectionRegistry, contract, _versions);
            var replacement = await ReplaceAssemblyCoreAsync(oldAssembly, newAssembly, gracefulTimeout,
                cancellationToken, preparation).ConfigureAwait(false);
            if (!replacement.Succeeded)
                await preparation.AbortBeforeCommitAsync().ConfigureAwait(false);
            completed = replacement.Succeeded;
            return new(replacement, participants.Select(static participant => participant.Outcome).ToArray());
        }
        finally
        {
            try
            {
                if (preparation is not null && !preparation.Published)
                    await preparation.AbortBeforeCommitAsync().ConfigureAwait(false);
            }
            finally
            {
                foreach (var participant in participants)
                    participant.Dispose();
                preparation?.PublishOutcomeObservations(completed);
            }
        }
    }

    private sealed class ServerVersionPreparation(
        IReadOnlyList<VersionCoordinationParticipant> peers, HashSet<ServerConnectionState> enrolled,
        ServerConnectionRegistry registry, long contract, EndpointVersionServices versions)
    {
        private VersionTarget _original;
        private bool _aborted;
        internal bool Published { get; private set; }

        internal bool HasExpiringCredential => peers.Any(static peer => peer.HasExpiringCredential);
        internal bool CanCommit(DateTimeOffset? now) => peers[0].CanContinueAt(now) && IsCohortStillComplete();

        private bool IsCohortStillComplete() => registry.SnapshotActive().All(peer =>
            !peer.Session.SupportsVersionCoordination || enrolled.Contains(peer) ||
            !peer.PreparedBindings.HasOpenTarget(_original));

        internal bool TryStage(FrozenDictionary<long, ServiceRegistration> current,
            FrozenDictionary<long, ServiceRegistration> candidate,
            SharpLinkDynamicModule oldModule, SharpLinkDynamicModule newModule, DateTimeOffset? now)
        {
            if (!current.TryGetValue(contract, out var before) ||
                !ReferenceEquals(before.Module, oldModule) || !candidate.TryGetValue(contract, out var after) ||
                !ReferenceEquals(after.Module, newModule))
                return false;
            _original = before.VersionTarget;
            if (!IsCohortStillComplete() || peers.Any(peer => !peer.CanContinueAt(now)))
                return false;
            var count = 0;
            foreach (var (id, service) in current)
            {
                if (!ReferenceEquals(service.Module, oldModule))
                    continue;
                if (!candidate.TryGetValue(id, out var next) || !ReferenceEquals(next.Module, newModule) ||
                    next.ContractType != service.ContractType || next.RegisteredContractFingerprint != service.RegisteredContractFingerprint)
                    return false;
                count++;
            }
            if (candidate.Values.Count(service => ReferenceEquals(service.Module, newModule)) != count)
                return false;
            foreach (var peer in peers)
                peer.Stage(contract, before.RegisteredContractFingerprint, _original, after.VersionTarget);
            return true;
        }

        internal async ValueTask<bool> NegotiateAsync()
        {
            foreach (var peer in peers)
                if (peer.Outcome.Change is { } change)
                    versions.PublishVersionNotice(new(VersionNoticeKind.Proposed, change, false));
            // Enroll without handing any peer a Candidate. A primary refusal cannot
            // leave another participant with an abandoned full transaction.
            await Task.WhenAll(peers.Select(static peer => peer.AdmitOfferAsync())).ConfigureAwait(false);
            if (!peers[0].OfferAdmitted)
                return false;

            // Candidate still goes ahead of committed invalidation on each enrolled Session.
            await Task.WhenAll(peers.Where(static peer => peer.OfferAdmitted)
                .Select(static peer => peer.DeclareAsync())).ConfigureAwait(false);
            if (peers[0].Terminated)
                return false;
            foreach (var peer in peers)
                peer.StartDecision();
            return await peers[0].IsReadyAsync().ConfigureAwait(false);
        }

        internal void MarkPublished()
        {
            foreach (var peer in peers)
                peer.KeepTargetBlocked();
            Published = true;
        }

        internal Task PublishActivationAsync()
        {
            // This runs after the registry publication and outside its lock.
            foreach (var peer in peers)
                if (peer.Outcome.Change is { } change)
                    versions.PublishVersionNotice(new(VersionNoticeKind.Published, change, true));
            return Task.WhenAll(peers.Select(static peer => peer.ActivateWhenReadyAsync()));
        }

        internal void PublishOutcomeObservations(bool completed)
        {
            foreach (var peer in peers)
            {
                var outcome = peer.Outcome;
                if (outcome.Change is not { } change)
                    continue;
                var kind = completed && outcome.ActivationSent
                    ? VersionNoticeKind.Completed
                    : outcome.DeclineReason != WireVersionDeclineReason.None
                        ? VersionNoticeKind.Declined
                        : VersionNoticeKind.Failed;
                versions.PublishVersionNotice(new(kind, change, Published, outcome.DeclineReason));
            }
        }

        internal async Task AbortBeforeCommitAsync()
        {
            if (_aborted || Published)
                return;
            _aborted = true;
            await Task.WhenAll(peers.Select(static peer => peer.AbortBeforeCommitAsync())).ConfigureAwait(false);
        }
    }

    private sealed class VersionCoordinationParticipant(
        PeerVersionOffer offer, VersionSessionAuthority authority, ILogger logger, RpcDeadline controlDeadline,
        RpcSession.VersionCoordinationScope scope, CancellationTokenSource budget) : IDisposable
    {
        private RpcSession Session => offer.Peer.Session;
        private CancellationToken ControlToken => budget.Token;
        private VersionCoordinationChange? _change;
        private bool _declared;
        private bool _remoteEnrollment;
        internal bool OfferAdmitted { get; private set; }
        private Task<bool>? _decision;
        private Guid _clientRegistration;
        private WireVersionDeclineReason _declineReason;
        private bool _activationSent;
        internal bool Terminated { get; private set; }
        internal bool HasExpiringCredential => offer.Peer.AuthenticationContext?.ExpiresAt.HasValue == true;
        private bool IsReady => !Terminated && !ControlToken.IsCancellationRequested &&
            offer.Peer.VersionControlReady && Session.CanAcceptCalls;
        internal bool CanContinueAt(DateTimeOffset? now) => IsReady &&
            offer.Peer.AuthenticationContext is { } authenticated && !authenticated.IsExpired(now);
        private bool CanContinue => IsReady && offer.Peer.AuthenticationContext is { } authenticated &&
            !authenticated.IsExpiredOn(Session.RuntimeContext.TimeProvider);
        internal PeerVersionActivation Outcome => new(_change, _clientRegistration, _declineReason,
            _activationSent, Terminated);

        internal static VersionCoordinationParticipant Acquire(PeerVersionOffer offer, VersionSessionAuthority authority,
            VersionCoordinationPolicy mode, ILogger logger, RpcDeadline controlDeadline, CancellationToken ct,
            EndpointVersionServices versions, bool requirePolicyDeferral)
        {
            var scope = offer.Peer.Session.EnterVersionCoordination(mode, offer.Initiator, offer.DecideLocally, requirePolicyDeferral, versions);
            try
            {
                var budget = CancellationTokenSource.CreateLinkedTokenSource(ct,
                    offer.Peer.ConnectionToken, offer.Peer.Session.LifetimeToken);
                return new(offer, authority, logger, controlDeadline, scope, budget);
            }
            catch
            {
                scope.Dispose();
                throw;
            }
        }

        internal void Stage(long contract, RpcHash128 hash, VersionTarget original, VersionTarget target)
        {
            var change = new VersionCoordinationChange(Session.NextVersionTransitionId(), offer.Initiator, authority, contract, hash, original, target);
            Session.BlockVersionTargetBinding(change);
            _change = change;
        }

        internal async Task AdmitOfferAsync()
        {
            if (!Session.SupportsVersionOfferAdmission)
            {
                OfferAdmitted = true;
                return;
            }
            try
            {
                await SendAsync(VersionCoordinationPhase.Offer).ConfigureAwait(false);
                var reply = await Session.ReadVersionCoordinationAsync(_change!.Value, VersionCoordinationPhase.Enrolled,
                    ControlToken, allowDecline: true).ConfigureAwait(false);
                _declineReason = reply.DeclineReason;
                OfferAdmitted = _remoteEnrollment = reply.Phase == VersionCoordinationPhase.Enrolled;
            }
            catch (Exception error)
            {
                Terminate(error);
            }
        }

        internal async Task DeclareAsync()
        {
            try
            {
                await SendAsync(VersionCoordinationPhase.Candidate).ConfigureAwait(false);
                _declared = true;
            }
            catch (Exception error) { Terminate(error); }
        }

        internal void StartDecision()
        {
            if (_declared && !Terminated)
                _decision = Task.Run(DecideAsync);
        }

        internal Task<bool> IsReadyAsync() => _decision ?? Task.FromResult(false);

        private async Task<bool> DecideAsync()
        {
            try
            {
                var change = _change!.Value;
                if (offer.Initiator == WireVersionInitiator.Client)
                    await Session.ReadVersionCoordinationAsync(change, VersionCoordinationPhase.Propose, ControlToken).ConfigureAwait(false);
                else
                    await SendAsync(VersionCoordinationPhase.Propose).ConfigureAwait(false);

                using var voting = CancellationTokenSource.CreateLinkedTokenSource(ControlToken, scope.DrainToken);
                var localDecision = await scope.DecideAsync(change, logger, controlDeadline, voting.Token).ConfigureAwait(false);
                if (localDecision != SharpLinkVersionDecision.Approve)
                {
                    await DeclineAsync(VersionCoordinationProjection.FromNonApproval(localDecision)).ConfigureAwait(false);
                    return false;
                }
                if (!CanContinue)
                {
                    await DeclineAsync(WireVersionDeclineReason.CandidateChanged).ConfigureAwait(false);
                    return false;
                }
                await SendAsync(VersionCoordinationPhase.Prepare).ConfigureAwait(false);
                var reply = await Session.ReadVersionCoordinationAsync(change, VersionCoordinationPhase.Ready, ControlToken,
                    allowDecline: true).ConfigureAwait(false);
                _declineReason = reply.DeclineReason;
                if (reply.Phase != VersionCoordinationPhase.Ready)
                    return false;

                // The query supplies a fact, not permission: both policies and Ready
                // already ran on this physical Session. Never substitute a different
                // installed generation even if its contract hash is the same.
                var inventory = await Session.QueryClientVersionInventoryCoreAsync(authority, ControlToken).ConfigureAwait(false);
                if (!CanContinue || inventory.Status != WireVersionInventoryStatus.Current ||
                    !inventory.Entries.Any(entry => entry.Contract == change.Contract && entry.Hash == change.Hash &&
                        entry.Target.Registration == reply.ClientRegistration))
                {
                    await DeclineAsync(WireVersionDeclineReason.CandidateChanged).ConfigureAwait(false);
                    return false;
                }
                _clientRegistration = reply.ClientRegistration;
                return true;
            }
            catch (Exception error)
            {
                Terminate(error);
                return false;
            }
        }

        internal void KeepTargetBlocked() => Session.KeepVersionTargetBlockedUntilActivated(_change!.Value);

        internal async Task ActivateWhenReadyAsync()
        {
            if (!await IsReadyAsync().ConfigureAwait(false))
                return;
            try
            {
                if (!CanContinue)
                {
                    await DeclineAsync(WireVersionDeclineReason.CandidateChanged).ConfigureAwait(false);
                    return;
                }
                await SendAsync(VersionCoordinationPhase.Activated).ConfigureAwait(false);
                _activationSent = true;
            }
            catch (Exception error) { Terminate(error); }
        }

        internal async Task AbortBeforeCommitAsync()
        {
            if (!_declared)
            {
                if (_remoteEnrollment && !Terminated)
                {
                    try { await DeclineAsync(WireVersionDeclineReason.CandidateChanged).ConfigureAwait(false); }
                    catch (Exception error) { Terminate(error); }
                }
                return;
            }
            if (Terminated)
            {
                await IsReadyAsync().ConfigureAwait(false);
                return;
            }
            if (_decision is { IsCompletedSuccessfully: true } decision)
            {
                if (decision.Result)
                {
                    try { await DeclineAsync(WireVersionDeclineReason.CandidateChanged).ConfigureAwait(false); }
                    catch (Exception error) { Terminate(error); }
                }
                return;
            }
            // A still-running decision may be between protocol phases. Terminate
            // just that attempt's peer rather than guessing a reusable phase.
            Terminate(new SharpLinkException(SharpLinkErrorCode.Unavailable, "The staged cohort did not commit."));
            await IsReadyAsync().ConfigureAwait(false);
        }

        private async ValueTask DeclineAsync(WireVersionDeclineReason reason)
        {
            await Session.SendVersionCoordinationAsync(new(VersionCoordinationPhase.Declined, _change!.Value, DeclineReason: reason),
                ControlToken).ConfigureAwait(false);
            _declineReason = reason;
        }

        private ValueTask SendAsync(VersionCoordinationPhase phase) =>
            Session.SendVersionCoordinationAsync(new(phase, _change!.Value), ControlToken);

        private void Terminate(Exception error)
        {
            Terminated = true;
            if (!Session.EndsVersionControlDuringDrain(error))
                Session.NotifyDisconnected(error);
        }

        public void Dispose()
        {
            budget.Dispose();
            scope.Dispose();
        }
    }
}
