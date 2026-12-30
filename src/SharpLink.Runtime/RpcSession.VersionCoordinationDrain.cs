using System.Threading.Channels;

namespace SharpLink.Runtime;

internal sealed partial class RpcSession
{
    // One bounded history per coordinating physical session. Keep no policies,
    // scopes or routes after the waiting application has left.
    private sealed class VersionExchange(VersionCoordinationChange change)
    {
        internal readonly VersionCoordinationChange Change = change;
        internal VersionCoordinationPhase Phase;
        internal bool EnrolledCandidate;
        internal bool AnnouncedByServer;
    }

    private VersionExchange? _lastVersionExchange;

    // A new peer phase can race the previous vote's flush continuation,
    // but only the latest vote can still be waiting for queue capacity.
    private ClientVoteAdmission? _clientVoteAdmission;

    private sealed class ClientVoteAdmission(CancellationToken ct, bool settling = false)
    {
        internal readonly bool Settling = settling;
        internal readonly CancellationTokenSource Source = CancellationTokenSource.CreateLinkedTokenSource(ct);
        private Task? _callbacks;

        // CancelAsync marks the token observed by the pump immediately,
        // without running queue cleanup under the topology or vote gate.
        internal void Cancel() => _callbacks ??= Source.CancelAsync();

        internal async ValueTask DisposeAsync()
        {
            if (_callbacks is { } callbacks)
                await callbacks.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            Source.Dispose();
        }
    }

    // The reader may resume after Draining has advanced to Stopping or Terminal.
    // A closed inbox is a retirement only if we made this cut on this Session.
    private volatile bool _versionInboxDrained;

    private void DrainVersionCoordination()
    {
        // No application callbacks or writes while the caller owns a topology gate.
        lock (_versionCoordinationGate)
        {
            if (_clientVoteAdmission is { Settling: false } vote)
                vote.Cancel();
            _versionCoordinationScope?.BeginDrain();
            _incomingVersionOffer?.EnrollmentChanged.TrySetResult();
            _versionInboxDrained = true;
            _versionCoordinationInbox?.Writer.TryComplete();
            ScheduleServerVersionDeclineLocked();
        }
    }

    internal bool EndsVersionControlDuringDrain(Exception error) =>
        ProtocolPhase == RpcSessionProtocolPhase.Draining &&
        (error is OutboundFramePhaseException { Phase: RpcSessionProtocolPhase.Draining } ||
         error is not SharpLinkException { Code: SharpLinkErrorCode.ProtocolViolation });

    private Exception VersionInboxFailure(CancellationToken ct)
    {
        if (PublishedFailure is { } failure)
            return failure;
        ct.ThrowIfCancellationRequested();
        return _versionInboxDrained || ProtocolPhase == RpcSessionProtocolPhase.Draining
            ? VersionControlDraining()
            : GetTerminalException();
    }

    private async ValueTask<VersionCoordinationMessage> ReadCoordinationReceiptAsync(CancellationToken ct,
        VersionCoordinationChange? change = null, VersionCoordinationPhase expected = default, bool allowDecline = false)
    {
        Channel<VersionCoordinationMessage> inbox;
        lock (_versionCoordinationGate)
        {
            if (_versionInboxDrained)
                throw VersionInboxFailure(ct);
            RequireVersionControlReady(Role);
            inbox = GetVersionCoordinationInbox();
        }
        VersionCoordinationMessage response;
        try
        {
            response = await inbox.Reader.ReadAsync(ct).ConfigureAwait(false);
        }
        catch (ChannelClosedException error) when (error.InnerException is null && _versionInboxDrained)
        {
            throw VersionInboxFailure(ct);
        }

        // Validate what was actually received before attributing the interrupted
        // wait to local retirement. A late continuation cannot authorize a vote.
        if (change.HasValue)
        {
            if (response.Change != change.Value ||
                (response.Phase != expected && (!allowDecline || response.Phase != VersionCoordinationPhase.Declined)))
                throw InvalidContractBindingFrame("Unexpected phase or identity in this version transition.");
        }
        else if (response.Phase != VersionCoordinationPhase.Candidate)
        {
            lock (_versionCoordinationGate)
            {
                if (response.Phase != VersionCoordinationPhase.Declined || !SupportsVersionOfferAdmission ||
                    _versionCoordinationScope?.AdmittedOffer != response.Change)
                    throw InvalidContractBindingFrame("A version transition must first declare an actual prepared candidate.");
            }
        }

        if (ProtocolPhase != RpcSessionProtocolPhase.Ready)
            throw VersionInboxFailure(ct);
        return response;
    }

    // The caller owns _versionCoordinationGate. Record both directions so an
    // answer already on the wire can still be checked after scope disposal.
    private VersionCoordinationPhase RecordVersionPhase(VersionCoordinationMessage message)
    {
        if (_lastVersionExchange?.Change != message.Change)
            _lastVersionExchange = new(message.Change);
        var previous = _lastVersionExchange!.Phase;
        if (message.Phase == VersionCoordinationPhase.Candidate)
            _lastVersionExchange.EnrolledCandidate = previous == VersionCoordinationPhase.Enrolled;
        _lastVersionExchange.Phase = message.Phase;
        return previous;
    }

    private void ObserveDrainingVersionPhase(VersionCoordinationMessage message)
    {
        var change = message.Change;
        var phase = message.Phase;
        var previous = _lastVersionExchange?.Phase;
        if (phase == VersionCoordinationPhase.Offer ||
            (phase == VersionCoordinationPhase.Candidate && !SupportsVersionOfferAdmission))
        {
            if ((_versionSessionAuthority != default || phase == VersionCoordinationPhase.Candidate) &&
                _versionSessionAuthority != change.Authority ||
                _lastVersionExchange is { } last && last.Change.Authority != change.Authority)
                throw InvalidContractBindingFrame("A late offer or candidate changed the physical Session authority.");
            if (previous is not (null or VersionCoordinationPhase.Activated or VersionCoordinationPhase.Declined))
                throw InvalidContractBindingFrame("A late version offer overlapped another transition.");
            ObserveVersionTransitionId(change.Id);
        }
        else
        {
            var valid = phase switch
            {
                VersionCoordinationPhase.Enrolled => previous == VersionCoordinationPhase.Offer,
                VersionCoordinationPhase.Candidate => previous == VersionCoordinationPhase.Enrolled,
                VersionCoordinationPhase.Propose => previous == VersionCoordinationPhase.Candidate,
                VersionCoordinationPhase.Prepare => previous == VersionCoordinationPhase.Propose,
                VersionCoordinationPhase.Ready => previous == VersionCoordinationPhase.Prepare,
                VersionCoordinationPhase.Activated => previous == VersionCoordinationPhase.Ready,
                VersionCoordinationPhase.Declined => Role == RpcSessionRole.Server
                    ? previous is VersionCoordinationPhase.Offer or VersionCoordinationPhase.Prepare
                    : previous is VersionCoordinationPhase.Enrolled or VersionCoordinationPhase.Propose or
                        VersionCoordinationPhase.Ready,
                _ => false
            };
            if (!valid || _lastVersionExchange?.Change != change)
                throw InvalidContractBindingFrame("A late version response changed the operation, identity or phase.");
        }
        RecordVersionPhase(message);
    }

    // A local pool resize can leave a strict 4.0 listener waiting for a
    // client-led proposal. Only that exact, already enrolled candidate may
    // advance to Prepare. Never enter approval, freeze a route or send Ready.
    internal async Task SettleDrainingVersionAsync()
    {
        VersionCoordinationMessage receipt;
        lock (_versionCoordinationGate)
        {
            if (Role != RpcSessionRole.Client || _receivedVersionGoAway ||
                ProtocolPhase != RpcSessionProtocolPhase.Draining || _lastVersionExchange is not { } exchange)
                return;
            var change = exchange.Change;
            if (exchange.Phase is VersionCoordinationPhase.Offer or VersionCoordinationPhase.Prepare)
                receipt = new(VersionCoordinationPhase.Declined, change,
                    DeclineReason: WireVersionDeclineReason.CandidateChanged);
            else if (exchange.Phase == VersionCoordinationPhase.Candidate &&
                exchange.EnrolledCandidate && change.Initiator == WireVersionInitiator.Client)
                receipt = new(VersionCoordinationPhase.Propose, change);
            else
                return;
            exchange.Phase = receipt.Phase;
        }
        using var timer = new CancellationTokenSource(ContractBindingTimeout, RuntimeContext.TimeProvider);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(timer.Token, LifetimeToken);
        var writer = RentFrameWriter();
        ClientVoteAdmission? admission = null;
        var transferred = false;
        try
        {
            using (writer.BeginPacketScope(ContractBindingWire.Coordination, ProtocolV2FrameFlags.None, receipt.Change.Id))
                ContractBindingWire.WriteCoordination(writer, receipt);
            lock (_versionCoordinationGate)
            {
                if (_receivedVersionGoAway)
                    return;
                admission = _clientVoteAdmission = new(budget.Token, settling: true);
            }
            transferred = true;
            await SendDrainingControlReceiptAsync(writer, admission.Source.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException error) when (_receivedVersionGoAway ||
            (LifetimeToken.IsCancellationRequested && !timer.IsCancellationRequested &&
             admission is not null && admission.Source.IsCancellationRequested &&
             error.CancellationToken == admission.Source.Token &&
             Volatile.Read(ref _terminal)?.Exception.Code == SharpLinkErrorCode.ConnectionClosed))
        {
            // Peer shutdown or physical teardown superseded this exact settlement wait.
        }
        catch (SharpLinkException error) when (
            Volatile.Read(ref _terminal)?.Exception.Code == SharpLinkErrorCode.ConnectionClosed &&
            (error.Code == SharpLinkErrorCode.ConnectionClosed ||
             error is OutboundFramePhaseException { Phase: RpcSessionProtocolPhase.Stopping or RpcSessionProtocolPhase.Terminal }))
        {
            // A close between selecting the receipt and flushing it also ends the peer's
            // wait. Preserve the coordinator's original failure and its cancellation cause.
        }
        finally
        {
            if (admission is not null)
            {
                lock (_versionCoordinationGate)
                    if (ReferenceEquals(_clientVoteAdmission, admission))
                        _clientVoteAdmission = null;
                await admission.DisposeAsync().ConfigureAwait(false);
            }
            if (!transferred)
                RuntimeContext.Buffers.Return(writer);
        }
    }
}
