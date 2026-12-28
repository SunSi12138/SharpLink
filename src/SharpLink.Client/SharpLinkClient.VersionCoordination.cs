namespace SharpLink.Client;

internal readonly record struct ClientVersionActivation(VersionCoordinationChange Change, ContractBindAck Binding, Guid LocalRegistration);

internal sealed partial class SharpLinkClient
{
    private readonly record struct ClientVersionCoordinationOutcome(
        VersionCoordinationChange Change, ClientVersionActivation? Activation, WireVersionDeclineReason DeclineReason);

    private volatile VersionCoordinationPolicy _versionCoordinationMode;
    internal VersionCoordinationPolicy VersionCoordinationMode
    {
        get => _versionCoordinationMode;
        set => _versionCoordinationMode = value;
    }

    internal VersionObservationQueue ConfigureVersionObserverCore(
        Func<VersionNotice, CancellationToken, ValueTask> observer)
        => _runtimeContext.ConfigureVersionObserverCore(observer, _logger);

    internal async Task<ClientVersionActivation?> NegotiateVersionReplacementAsync(
        WireVersionInitiator localChoice,
        Func<VersionCoordinationChange, CancellationToken, ValueTask<bool>>? approveLocally,
        CancellationToken cancellationToken)
        => (await NegotiateVersionReplacementCoreAsync(localChoice, VersionCoordinationProjection.AdaptApproval(approveLocally),
            null, null, cancellationToken)
            .ConfigureAwait(false)).Activation;

    internal async ValueTask<SharpLinkClientVersionChangeResult> JoinVersionChangeAsync(
        RpcLocalContract local, SharpLinkVersionParticipant participant,
        Func<SharpLinkVersionChange, CancellationToken, ValueTask<SharpLinkVersionDecision>>? approveLocally,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(local);
        cancellationToken.ThrowIfCancellationRequested();
        var registration = _assemblyRegistry.ResolvePreparedLocalContract(local);
        if (registration.Module is null)
            throw new SharpLinkException(SharpLinkErrorCode.FailedPrecondition,
                "Version coordination requires an installed dynamic contract.");
        var outcome = await NegotiateVersionReplacementCoreAsync(
            VersionCoordinationProjection.ToInitiator(participant.Initiator),
            VersionCoordinationProjection.ToApproval(approveLocally), registration, participant.Session, cancellationToken)
            .ConfigureAwait(false);
        return new(VersionCoordinationProjection.ToChange(outcome.Change),
            VersionCoordinationProjection.ToDeclineReason(outcome.DeclineReason), outcome.Activation?.LocalRegistration);
    }

    private async Task<ClientVersionCoordinationOutcome> NegotiateVersionReplacementCoreAsync(
        WireVersionInitiator localChoice,
        Func<VersionCoordinationChange, CancellationToken, ValueTask<SharpLinkVersionDecision>>? approveLocally,
        ClientProxyRegistration? expectedRegistration, SharpLinkVersionSession? expectedSession,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var mode = VersionCoordinationMode;
        if (expectedSession.HasValue && mode == VersionCoordinationPolicy.Disabled)
            throw new SharpLinkException(SharpLinkErrorCode.FailedPrecondition, "Local policy disabled version coordination.");
        var connection = expectedSession is { } peer ? RequireVersionConnection(peer) : RequireSingleVersionConnection();
        var session = connection.Session;
        using var ownership = session.EnterVersionCoordination(mode, localChoice, approveLocally,
            requirePolicyDeferral: expectedSession.HasValue);
        var clock = _runtimeContext.TimeProvider;
        var controlDeadline = RpcDeadline.Create(VersionApprovalScheduler.ControlTimeout, clock);
        using var timer = new CancellationTokenSource(controlDeadline.GetRemaining(clock), clock);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timer.Token, session.LifetimeToken);
        var ct = budget.Token;
        ContractPreparation? reserved = null;
        VersionCoordinationChange? observedChange = null;
        var observation = VersionNoticeKind.Failed;
        var declineReason = WireVersionDeclineReason.None;

        try
        {
            var availability = await session.ReadVersionCoordinationAsync(ct).ConfigureAwait(false);
            if (availability.Phase == VersionCoordinationPhase.Declined && session.SupportsVersionOfferAdmission &&
                ownership.MatchesAdmittedOffer(availability.Change))
            {
                observedChange = availability.Change;
                return Declined(availability.Change, availability.DeclineReason);
            }
            if (availability.Phase != VersionCoordinationPhase.Candidate)
                throw RpcSession.InvalidContractBindingFrame("A version transition must first declare an actual prepared candidate.");
            var change = availability.Change;
            if (change.Initiator != localChoice)
                throw new SharpLinkException(SharpLinkErrorCode.FailedPrecondition, "The announced candidate has a different initiator.");
            observedChange = change;
            _runtimeContext.PublishVersionNotice(new(VersionNoticeKind.Proposed, change, false));
            if (localChoice == WireVersionInitiator.Client)
                await session.SendVersionCoordinationAsync(new(VersionCoordinationPhase.Propose, change), ct).ConfigureAwait(false);
            else
                await session.ReadVersionCoordinationAsync(change, VersionCoordinationPhase.Propose, ct).ConfigureAwait(false);

            var prepared = await session.ReadVersionCoordinationAsync(change, VersionCoordinationPhase.Prepare,
                ct, allowDecline: true).ConfigureAwait(false);
            if (prepared.Phase == VersionCoordinationPhase.Declined)
                return Declined(change, prepared.DeclineReason);
            // A negotiated Session may finish a paired exchange after the local
            // application switched off approvals. Decline before acquiring assets or freezing R1.
            if (ownership.Mode == VersionCoordinationPolicy.Disabled)
                return await RefuseAsync(change, WireVersionDeclineReason.Policy).ConfigureAwait(false);
            if (session.ReadVersionCandidateSource(change) is not { } source)
                return await RefuseAsync(change, WireVersionDeclineReason.SourceUnavailable).ConfigureAwait(false);
            var sourceReceipt = source.Acknowledgement;

            var registration = FindVersionCompatibleLocalRegistration(change.Contract);
            if (expectedRegistration is not null && !ReferenceEquals(expectedRegistration, registration))
                return await RefuseAsync(change, WireVersionDeclineReason.LocalAssetMissing).ConfigureAwait(false);
            if (registration?.Module is not { } module ||
                !module.TryAcquire(stream: false, out var localLease))
                return await RefuseAsync(change, WireVersionDeclineReason.LocalAssetMissing).ConfigureAwait(false);
            using (localLease)
            {
                // Local generated assets must actually exist. Remote approval cannot
                // install them, and the local registry is rechecked after policy awaits.
                if (module.Manifest.RpcAssemblyHash != change.Hash)
                    return await RefuseAsync(change, WireVersionDeclineReason.LocalAssetIncompatible).ConfigureAwait(false);
                var decision = await ownership.DecideAsync(change, _logger, controlDeadline, ct).ConfigureAwait(false);
                if (decision != SharpLinkVersionDecision.Approve)
                    return await RefuseAsync(change, VersionCoordinationProjection.FromNonApproval(decision)).ConfigureAwait(false);
                if (!IsStillLocalVersionRegistration(change.Contract, registration))
                    return await RefuseAsync(change, WireVersionDeclineReason.LocalAssetMissing).ConfigureAwait(false);
                var preparation = registration.ContractPreparationState.Get();
                var currentConnections = CaptureReadyPreparationConnections();
                var soleReadyConnection = currentConnections.Length == 1 && ReferenceEquals(currentConnections[0], connection);
                bool establishPin;
                lock (preparation.Gate)
                {
                    if (preparation.TryReserveResume(connection, sourceReceipt, soleReadyConnection, out establishPin))
                        reserved = preparation;
                }
                if (reserved is null)
                    return await RefuseAsync(change, WireVersionDeclineReason.SourceUnavailable).ConfigureAwait(false);
                if (!session.TryFreezeVersionSource(change, out var drained))
                    return await RefuseAsync(change, WireVersionDeclineReason.SourceUnavailable).ConfigureAwait(false);
                await drained.WaitAsync(ct).ConfigureAwait(false);
                await session.SendVersionCoordinationAsync(new(VersionCoordinationPhase.Ready, change, module.VersionRegistration),
                    ct).ConfigureAwait(false);
                var activated = await session.ReadVersionCoordinationAsync(change, VersionCoordinationPhase.Activated,
                    ct, allowDecline: true).ConfigureAwait(false);
                if (activated.Phase == VersionCoordinationPhase.Declined)
                {
                    // The client has detached its source. If the server did not
                    // publish, no registry cut will reclaim that old binding.
                    await session.ReleaseFrozenVersionSourceAsync(change, ct).ConfigureAwait(false);
                    return Declined(change, activated.DeclineReason);
                }
                if (!IsStillLocalVersionRegistration(change.Contract, registration))
                    throw new SharpLinkException(SharpLinkErrorCode.Unavailable, "The prepared local contract changed before activation.");
                var binding = await session.PrepareContractBindingAsync(new(change.Contract, change.Hash, change.Target),
                    ct, resuming: change, logger: _logger).ConfigureAwait(false);
                if (binding.Status == ContractBindStatus.Full)
                    throw CreatePreparedBindingCapacityError();
                if (binding.Status != ContractBindStatus.Bound || binding.Target != change.Target ||
                    binding.Authority != change.Authority)
                    throw new SharpLinkException(SharpLinkErrorCode.Unavailable, "The exact activated target is no longer bindable.");
                var route = session.CapturePreparedRoute(change.Contract);
                lock (preparation.Gate)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!IsStillLocalVersionRegistration(change.Contract, registration) ||
                        !IsPreparationConnectionCurrent(connection) ||
                        route.Acknowledgement != binding || !route.IsOpenOn(session))
                        throw PreparedBindingSite.Unavailable();
                    preparation.PublishResume(connection, sourceReceipt, new(connection, route, binding), establishPin);
                }
                observation = VersionNoticeKind.Completed;
                return new(change, new(change, binding, module.VersionRegistration), WireVersionDeclineReason.None);
            }
        }
        catch (Exception error)
        {
            // Check the original lifetime before abort cleanup can disconnect the Session.
            var endedSession = expectedSession.HasValue && error is OperationCanceledException &&
                !cancellationToken.IsCancellationRequested && !timer.IsCancellationRequested &&
                session.LifetimeToken.IsCancellationRequested;
            // Before accepting an offer there is no ambiguous remote transition to unwind.
            // Atomically close that enrollment so a racing offer cannot claim an exiting scope.
            if (!session.SupportsVersionOfferAdmission || ownership.CloseEnrollmentForAbort() ||
                error is not OperationCanceledException)
                session.NotifyDisconnected(error);
            if (endedSession)
                throw new SharpLinkException(SharpLinkErrorCode.Unavailable,
                    "The selected connection ended during version coordination.", error);
            throw;
        }
        finally
        {
            if (reserved is not null)
            {
                lock (reserved.Gate)
                    reserved.ReleaseResume(connection);
            }
            if (observedChange is { } change)
            {
                _runtimeContext.PublishVersionNotice(new(observation, change,
                    observation == VersionNoticeKind.Completed, declineReason));
            }
        }

        ClientVersionCoordinationOutcome Declined(VersionCoordinationChange change, WireVersionDeclineReason reason)
        {
            observation = VersionNoticeKind.Declined;
            declineReason = reason;
            return new(change, null, reason);
        }

        async ValueTask<ClientVersionCoordinationOutcome> RefuseAsync(VersionCoordinationChange change, WireVersionDeclineReason reason)
        {
            await session.SendVersionCoordinationAsync(new(VersionCoordinationPhase.Declined, change, DeclineReason: reason),
                ct).ConfigureAwait(false);
            return Declined(change, reason);
        }
    }

    private ClientProxyRegistration? FindVersionCompatibleLocalRegistration(long contract)
        => _assemblyRegistry.CaptureProxySnapshot().Values.SingleOrDefault(item => item.Descriptor.ContractId == contract);

    private bool IsStillLocalVersionRegistration(long contract, ClientProxyRegistration registration) =>
        ReferenceEquals(FindVersionCompatibleLocalRegistration(contract), registration) &&
        registration.Module?.State == SharpLinkDynamicModuleState.Running;
}
