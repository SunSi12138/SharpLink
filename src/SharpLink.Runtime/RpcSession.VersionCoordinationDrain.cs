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
    }

    private VersionExchange? _lastVersionExchange;

    private void DrainVersionCoordination()
    {
        // No application callbacks or writes while the caller owns a topology gate.
        lock (_versionCoordinationGate)
        {
            _versionCoordinationScope?.BeginDrain();
            _incomingVersionOffer?.EnrollmentChanged.TrySetResult();
            _versionCoordinationInbox?.Writer.TryComplete();
        }
    }

    internal bool EndsVersionControlDuringDrain(Exception error) =>
        ProtocolPhase == RpcSessionProtocolPhase.Draining &&
        (error is OutboundFramePhaseException { Phase: RpcSessionProtocolPhase.Draining } ||
         error is not SharpLinkException { Code: SharpLinkErrorCode.ProtocolViolation });

    private async ValueTask<VersionCoordinationMessage> ReadCoordinationReceiptAsync(CancellationToken ct)
    {
        Channel<VersionCoordinationMessage> inbox;
        lock (_versionCoordinationGate)
        {
            RequireVersionControlReady(Role);
            inbox = GetVersionCoordinationInbox();
        }
        try
        {
            var message = await inbox.Reader.ReadAsync(ct).ConfigureAwait(false);
            RequireVersionControlReady(Role);
            return message;
        }
        catch (ChannelClosedException) when (ProtocolPhase == RpcSessionProtocolPhase.Draining)
        {
            throw VersionControlDraining();
        }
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
            if (Role != RpcSessionRole.Client || ProtocolPhase != RpcSessionProtocolPhase.Draining ||
                _lastVersionExchange is not { } exchange)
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
        var transferred = false;
        try
        {
            using (writer.BeginPacketScope(ContractBindingWire.Coordination, ProtocolV2FrameFlags.None, receipt.Change.Id))
                ContractBindingWire.WriteCoordination(writer, receipt);
            transferred = true;
            await SendDrainingControlReceiptAsync(writer, budget.Token).ConfigureAwait(false);
        }
        finally
        {
            if (!transferred)
                RuntimeContext.Buffers.Return(writer);
        }
    }
}
