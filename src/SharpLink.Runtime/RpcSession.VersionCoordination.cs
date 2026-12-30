using System.Threading.Channels;
using Microsoft.Extensions.Logging;

namespace SharpLink.Runtime;

internal sealed partial class RpcSession
{
    private readonly Lock _versionCoordinationGate = new();
    private Channel<VersionCoordinationMessage>? _versionCoordinationInbox;
    private VersionCoordinationScope? _versionCoordinationScope;
    private ulong _versionTransitionId;
    private VersionCoordinationChange? _versionActivationNotSent;
    private bool _keepVersionTargetBlocked;
    private VersionCoordinationChange? _versionCandidate;
    private PreparedContractRoute? _versionCandidateSource;
    private bool _versionSourceFrozen;
    private VersionCoordinationPolicy _handshakeVersionCoordinationMode;

    internal bool SupportsVersionCoordination => (NegotiatedCapabilities & ContractBindingWire.CoordinationCapability) != 0;
    private bool SupportsVersionPolicyDeferral => SupportsVersionCoordination &&
        (NegotiatedCapabilities & ContractBindingWire.PolicyDeferralCapability) != 0;
    internal VersionCoordinationPolicy HandshakeVersionCoordinationPolicy => _handshakeVersionCoordinationMode;

    // Handshake capability belongs to the physical Session. Application policy
    // is captured separately by each subsequent coordination scope.
    internal void ConfigureVersionCoordination(VersionCoordinationPolicy mode)
    {
        if (ProtocolPhase != RpcSessionProtocolPhase.Handshaking)
            throw InvalidContractBindingFrame("Version coordination must be configured before this Session's handshake.");
        if (mode is < VersionCoordinationPolicy.Disabled or > VersionCoordinationPolicy.Automatic)
            throw new ArgumentOutOfRangeException(nameof(mode));
        _handshakeVersionCoordinationMode = mode;
    }

    internal VersionCoordinationScope EnterVersionCoordination(VersionCoordinationPolicy mode, WireVersionInitiator initiator,
        Func<VersionCoordinationChange, CancellationToken, ValueTask<SharpLinkVersionDecision>>? manualDecision,
        bool requirePolicyDeferral = false, EndpointVersionServices? versions = null)
    {
        EnsureVersionCoordinationAvailable();
        if (requirePolicyDeferral && mode == VersionCoordinationPolicy.Manual && !SupportsVersionPolicyDeferral)
            throw new SharpLinkException(SharpLinkErrorCode.FailedPrecondition,
                "Manual version policy requires both peers to support deferral.");
        lock (_versionCoordinationGate)
        {
            RequireVersionControlReady(Role);
            if (_versionCoordinationScope is not null)
                throw new SharpLinkException(SharpLinkErrorCode.ResourceExhausted, "This Session is already coordinating a version.");
            if (_keepVersionTargetBlocked)
                throw new SharpLinkException(SharpLinkErrorCode.Unavailable, "This Session must refresh before another version transition.");
            if (mode is < VersionCoordinationPolicy.Disabled or > VersionCoordinationPolicy.Automatic)
                throw new ArgumentOutOfRangeException(nameof(mode));
            if (mode == VersionCoordinationPolicy.Manual)
                ArgumentNullException.ThrowIfNull(manualDecision);
            else if (manualDecision is not null)
                throw new ArgumentException("An application approval callback is used only in Manual mode.", nameof(manualDecision));
            var scope = new VersionCoordinationScope(this, mode, initiator, manualDecision, versions);
            _versionCoordinationScope = scope;
            _incomingVersionOffer?.EnrollmentChanged.TrySetResult();
            return scope;
        }
    }

    internal ulong NextVersionTransitionId()
    {
        lock (_versionCoordinationGate)
            return checked(++_versionTransitionId);
    }

    // Caller owns the coordination gate.
    private void ObserveVersionTransitionId(ulong id)
    {
        if (id <= _versionTransitionId)
            throw InvalidContractBindingFrame("The version transition did not advance on this physical Session.");
        _versionTransitionId = id;
    }

    private static void ValidateCoordinationDirection(VersionCoordinationMessage message, bool sentByClient)
    {
        var fromClient = message.Phase is VersionCoordinationPhase.Ready or VersionCoordinationPhase.Declined or VersionCoordinationPhase.Enrolled ||
            (message.Phase == VersionCoordinationPhase.Propose && message.Change.Initiator == WireVersionInitiator.Client);
        var fromServer = message.Phase is VersionCoordinationPhase.Candidate or VersionCoordinationPhase.Prepare or VersionCoordinationPhase.Activated or
            VersionCoordinationPhase.Declined or VersionCoordinationPhase.Offer ||
            (message.Phase == VersionCoordinationPhase.Propose && message.Change.Initiator == WireVersionInitiator.Server);
        if (!(sentByClient ? fromClient : fromServer))
            throw InvalidContractBindingFrame("Version coordination exceeded the Session's role or inbox.");
    }

    internal Task? OnVersionCoordination(ulong id, ReadOnlySequence<byte> payload,
        Func<VersionCoordinationPolicy>? readLivePolicy = null)
    {
        EnsureVersionCoordinationAvailable();
        var message = ContractBindingWire.ReadCoordination(id, payload);
        ValidateVersionCoordinationCapabilities(message);

        ValidateCoordinationDirection(message, Role == RpcSessionRole.Server);
        if (message.Phase == VersionCoordinationPhase.Offer)
            return ObserveVersionOffer(message.Change, readLivePolicy!);

        lock (_versionCoordinationGate)
            lock (_preparedBindingGate)
            {
                if (ProtocolPhase == RpcSessionProtocolPhase.Draining)
                {
                    ObserveDrainingVersionPhase(message);
                    ScheduleServerVersionDeclineLocked();
                }
                else
                {
                    if (message.Phase == VersionCoordinationPhase.Candidate)
                        ObserveVersionCandidate(message.Change);
                    RecordVersionPhase(message);
                    if (!GetVersionCoordinationInbox().Writer.TryWrite(message))
                        throw InvalidContractBindingFrame("The bounded version coordination inbox was full.");
                    return null;
                }
            }
        return Role == RpcSessionRole.Client ? SettleDrainingVersionAsync() : null;
    }

    private void ObserveVersionCandidate(VersionCoordinationChange change)
    {
        if (SupportsVersionOfferAdmission)
        {
            if (_versionCoordinationScope?.AdmittedOffer != change)
                throw InvalidContractBindingFrame("A candidate did not match the enrolled offer.");
        }
        else
        {
            ObserveVersionTransitionId(change.Id);
        }

        if (_versionCandidate.HasValue || _versionSessionAuthority != change.Authority)
            throw InvalidContractBindingFrame("A candidate did not belong to this Session's negotiated authority.");
        _versionCandidate = change;
        // Capture on the ordered reader, before Invalidate can remove a lagging peer's old route.
        if (_preparedBindings.TryGetValue(change.Contract, out var route) &&
            route.Candidate is null && route.Target == change.Original && route.Hash == change.Hash)
            _versionCandidateSource = route;
    }

    internal ValueTask<VersionCoordinationMessage> ReadVersionCoordinationAsync(CancellationToken cancellationToken)
        => ReadCoordinationReceiptAsync(cancellationToken);

    internal ValueTask<VersionCoordinationMessage> ReadVersionCoordinationAsync(VersionCoordinationChange change,
        VersionCoordinationPhase expected, CancellationToken ct, bool allowDecline = false)
        => ReadCoordinationReceiptAsync(ct, change, expected, allowDecline);

    private Channel<VersionCoordinationMessage> GetVersionCoordinationInbox() =>
        LazyInitializer.EnsureInitialized(ref _versionCoordinationInbox, static () =>
            Channel.CreateBounded<VersionCoordinationMessage>(new BoundedChannelOptions(4)
            {
                SingleReader = true,
                SingleWriter = true,
                AllowSynchronousContinuations = false
            }));

    internal void BlockVersionTargetBinding(VersionCoordinationChange change)
    {
        lock (_versionCoordinationGate)
            _versionActivationNotSent = change;
    }

    internal bool MayBindVersionTarget(VersionTarget target)
    {
        lock (_versionCoordinationGate)
            return _versionActivationNotSent is not { } change || change.Target != target;
    }

    internal void KeepVersionTargetBlockedUntilActivated(VersionCoordinationChange change)
    {
        lock (_versionCoordinationGate)
        {
            if (_versionActivationNotSent != change)
                throw InvalidContractBindingFrame("A coordinated publication lost its per-Session target gate.");
            _keepVersionTargetBlocked = true;
        }
    }

    internal async ValueTask SendVersionCoordinationAsync(VersionCoordinationMessage message, CancellationToken ct)
    {
        EnsureVersionCoordinationAvailable();
        ValidateVersionCoordinationCapabilities(message);
        ValidateCoordinationDirection(message, Role == RpcSessionRole.Client);
        ct.ThrowIfCancellationRequested();
        if (Role == RpcSessionRole.Server)
        {
            var packet = EncodeServerCoordination(message);
            await SendServerVersionControlAsync(packet, message, ct).ConfigureAwait(false);
            return;
        }
        VersionCoordinationPhase previous;
        ClientVoteAdmission admission;
        lock (_versionCoordinationGate)
        {
            RequireVersionControlReady(Role);
            admission = _clientVoteAdmission = new(ct);
            previous = RecordVersionPhase(message);
        }
        IRpcByteBufferWriter? writer = null;
        PooledFlushCompletion? flush = null;
        var transferred = false;
        var admitted = false;
        try
        {
            writer = RentFrameWriter();
            using (writer.BeginPacketScope(ContractBindingWire.Coordination, ProtocolV2FrameFlags.None, message.Change.Id))
                ContractBindingWire.WriteCoordination(writer, message);

            // A cancelled capacity wait withdraws this vote. Cancellation of
            // the physical flush wait cannot recall a vote already in the FIFO.
            flush = RentFlushCompletion();
            transferred = true;
            writer = PrepareOutboundFrame(writer, ct);
            var pump = GetOrCreatePumpOrReturn(writer);
            var frame = CreateFrameOrReturn(writer, forceFlush: true, null, directCompletion: flush);
            var result = await pump.EnqueueAsync(frame, admission.Source.Token).ConfigureAwait(false);
            if (result != SendEnqueueResult.Accepted)
                throw CreateSendEnqueueFailure(result);
            admitted = true;
            await flush.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OutboundFramePhaseException error) when (error.Phase == RpcSessionProtocolPhase.Draining)
        {
            throw VersionControlDraining();
        }
        finally
        {
            lock (_versionCoordinationGate)
            {
                if (ReferenceEquals(_clientVoteAdmission, admission))
                    _clientVoteAdmission = null;
                // Never overwrite a newer receipt from the ordered reader.
                if (!admitted && _lastVersionExchange is { } exchange &&
                    exchange.Change == message.Change && exchange.Phase == message.Phase)
                    exchange.Phase = previous;
            }
            await admission.DisposeAsync().ConfigureAwait(false);
            if (!admitted)
                flush?.AbandonUnaccepted();
            if (!transferred && writer is not null)
                RuntimeContext.Buffers.Return(writer);
        }
    }

    internal PreparedContractRoute? ReadVersionCandidateSource(VersionCoordinationChange change)
    {
        lock (_preparedBindingGate)
            return _versionCandidate == change ? _versionCandidateSource : null;
    }

    internal async ValueTask<bool> FreezeVersionSourceAsync(VersionCoordinationChange change, CancellationToken ct)
    {
        Task drained;
        long schemaToken = 0;
        lock (_preparedBindingGate)
        {
            RequireVersionControlReady(Role);
            if (_versionCandidate != change || _versionCandidateSource is not { } route ||
                (_preparedBindings.TryGetValue(change.Contract, out var current)
                    ? !ReferenceEquals(current, route) : !IsPreparedBindingRetired(route.Token)) ||
                _versionSourceFrozen)
                throw InvalidContractBindingFrame("Preparation lost its captured original binding on this Session.");
            if (_pendingContractBind is not null || _preparedBindingReleasePending)
                return false;
            // From here through resume or decline, the transition owns the Session's
            // binding control. Already-prepared RPCs use their existing routes.
            _versionSourceFrozen = true;
            _preparedBindings.Remove(change.Contract);
            drained = route.Retire();
            // No independent schema publisher may append an old head after Ready.
            // Only the generated source resumes through the exact version vote.
            if (_schemaBindings is { } bindings && bindings.Remove(change.Contract, out var schema))
            {
                schemaToken = schema.Route.Token;
                drained = Task.WhenAll(drained, schema.Route.Retire());
            }
        }
        await drained.WaitAsync(ct).ConfigureAwait(false);
        if (schemaToken != 0)
            await SendContractBindingReleaseAsync(schemaToken, ct).ConfigureAwait(false);
        return true;
    }

    internal ValueTask ReleaseFrozenVersionSourceAsync(VersionCoordinationChange change, CancellationToken ct)
    {
        long token;
        lock (_preparedBindingGate)
        {
            if (_versionCandidate != change || !_versionSourceFrozen || _versionCandidateSource is not { } route)
                throw InvalidContractBindingFrame("Releasing a frozen binding requires its exact version transition.");
            token = route.Token;
        }
        // Ready was sent only after the last source publisher exited. Release
        // follows it on that same FIFO and is harmless if a registry cut won.
        return SendContractBindingReleaseAsync(token, ct);
    }

    private void EnsureVersionCoordinationAvailable()
    {
        EnsureBindingRetirementPhase(Role);
        if (!SupportsVersionCoordination)
            throw new SharpLinkException(SharpLinkErrorCode.FailedPrecondition, "Version coordination was not negotiated by both peers.");
    }

    private void ValidateVersionCoordinationCapabilities(VersionCoordinationMessage message)
    {
        if (UsesVersionOfferAdmission(message) && !SupportsVersionOfferAdmission)
            throw InvalidContractBindingFrame("Offer admission was not negotiated on this physical Session.");
        if (message.DeclineReason == WireVersionDeclineReason.PolicyDeferred && !SupportsVersionPolicyDeferral)
            throw InvalidContractBindingFrame("Policy deferral was not negotiated on this physical Session.");
    }

    internal sealed class VersionCoordinationScope(RpcSession session, VersionCoordinationPolicy mode,
        WireVersionInitiator initiator, Func<VersionCoordinationChange, CancellationToken, ValueTask<SharpLinkVersionDecision>>? manualDecision,
        EndpointVersionServices? versions) : IDisposable
    {
        // An active vote may be awaiting a manual decision or a frozen
        // source rather than its inbox. Wake those waits without running a
        // cancellation callback inline under the topology owner's locks.
        private readonly CancellationTokenSource _drain = new();
        private Task? _drainCallbacks;
        internal CancellationToken DrainToken => _drain.Token;
        internal void BeginDrain() => _drainCallbacks ??= _drain.CancelAsync();

        internal SharpLinkException? GetRetirementFailure(OperationCanceledException error,
            CancellationToken vote, CancellationToken caller, CancellationToken timeout)
        {
            if (caller.IsCancellationRequested || timeout.IsCancellationRequested)
                return null;

            // Shutdown can advance past Draining before it cancels the physical lifetime.
            // Only the vote and source-freeze waits use this scope's linked drain token.
            var drainedVote = _drain.IsCancellationRequested && vote.IsCancellationRequested &&
                error.CancellationToken == vote;
            return drainedVote || session.LifetimeToken.IsCancellationRequested
                ? new SharpLinkException(SharpLinkErrorCode.Unavailable,
                    "The selected connection ended during version coordination.", error)
                : null;
        }

        private async Task DisposeAfterCancellationAsync(Task callbacks)
        {
            await callbacks.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            _drain.Dispose();
        }

        internal VersionCoordinationPolicy Mode => mode;
        internal WireVersionInitiator Initiator => initiator;
        internal VersionCoordinationChange? AdmittedOffer { get; set; }
        internal bool EnrollmentClosed { get; private set; }

        internal bool CloseEnrollmentForAbort()
        {
            lock (session._versionCoordinationGate)
            {
                EnrollmentClosed = true;
                return AdmittedOffer.HasValue;
            }
        }

        // A live policy update never recategorizes a decision admitted under the old policy,
        // and never changes what this Session is able to send or read while settling it.
        internal ValueTask<SharpLinkVersionDecision> DecideAsync(VersionCoordinationChange change, ILogger logger,
            RpcDeadline controlDeadline, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            session.RequireVersionControlReady(session.Role);
            return mode == VersionCoordinationPolicy.Manual
                ? (versions?.VersionApprovals ?? session.RuntimeContext.VersionApprovals).DecideAsync(change, manualDecision!, logger,
                    session.RuntimeContext.TimeProvider, controlDeadline, ct)
                : ValueTask.FromResult(mode == VersionCoordinationPolicy.Automatic
                    ? SharpLinkVersionDecision.Approve : SharpLinkVersionDecision.Reject);
        }

        public void Dispose()
        {
            lock (session._versionCoordinationGate)
            {
                lock (session._preparedBindingGate)
                {
                    session._versionCandidate = null;
                    session._versionCandidateSource = null;
                    if (session._versionSourceFrozen)
                    {
                        session._versionSourceFrozen = false;
                        session.SignalBindingControlSettled();
                    }
                }
                if (!session._keepVersionTargetBlocked)
                    session._versionActivationNotSent = null;
                session._versionCoordinationScope = null;
            }
            if (_drainCallbacks is { } callbacks)
                _ = DisposeAfterCancellationAsync(callbacks);
            else
                _drain.Dispose();
        }
    }
}
