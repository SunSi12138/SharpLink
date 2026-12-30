namespace SharpLink.Runtime;

internal sealed partial class RpcSession
{
    private static readonly TimeSpan VersionOfferEnrollmentWindow = TimeSpan.FromMilliseconds(500);
    private PendingVersionOffer? _incomingVersionOffer;

    internal bool SupportsVersionOfferAdmission => SupportsVersionCoordination &&
        (NegotiatedCapabilities & ContractBindingWire.OfferAdmissionCapability) != 0;

    internal bool VersionOfferPendingForDiagnostics
    {
        get { lock (_versionCoordinationGate) return _incomingVersionOffer is not null; }
    }

    private static bool UsesVersionOfferAdmission(in VersionCoordinationMessage message) =>
        message.Phase is VersionCoordinationPhase.Offer or VersionCoordinationPhase.Enrolled ||
        message.DeclineReason is WireVersionDeclineReason.PeerDisabled or
            WireVersionDeclineReason.ApprovalRequired or WireVersionDeclineReason.PeerNotEnrolled;

    private Task ObserveVersionOffer(VersionCoordinationChange change, Func<VersionCoordinationPolicy> readLivePolicy)
    {
        PendingVersionOffer? pending = null;
        lock (_versionCoordinationGate)
            lock (_preparedBindingGate)
            {
                var offer = new VersionCoordinationMessage(VersionCoordinationPhase.Offer, change);
                if (ProtocolPhase == RpcSessionProtocolPhase.Draining)
                    ObserveDrainingVersionPhase(offer);
                else
                {
                    if (_incomingVersionOffer is not null || _versionCoordinationScope?.AdmittedOffer is not null)
                        throw InvalidContractBindingFrame("The physical Session already has an offer.");
                    if (_versionSessionAuthority != default && _versionSessionAuthority != change.Authority)
                        throw InvalidContractBindingFrame("An incoming offer changed the physical Session authority.");
                    // An authenticated Ready peer can offer before any business Binding.
                    // This observes identity only; Candidate still needs the exact source route.
                    _versionSessionAuthority = change.Authority;
                    ObserveVersionTransitionId(change.Id);
                    RecordVersionPhase(offer);
                    _incomingVersionOffer = pending = new(change);
                }
            }
        return pending is null ? SettleDrainingVersionAsync() : SettleVersionOfferAsync(pending, readLivePolicy);
    }

    private async Task SettleVersionOfferAsync(PendingVersionOffer pending, Func<VersionCoordinationPolicy> readLivePolicy)
    {
        try
        {
            bool mayAwaitEnrollment;
            lock (_versionCoordinationGate)
                mayAwaitEnrollment = _versionCoordinationScope is null && readLivePolicy() != VersionCoordinationPolicy.Disabled;

            // A server may start first. Leave the regular receive loop free for unrelated
            // RPCs while an application decides whether to enroll; no policy is invoked here.
            if (mayAwaitEnrollment)
            {
                try
                {
                    await pending.EnrollmentChanged.Task.WaitAsync(VersionOfferEnrollmentWindow,
                        RuntimeContext.TimeProvider, LifetimeToken).ConfigureAwait(false);
                }
                catch (TimeoutException) { }
            }

            WireVersionDeclineReason reason;
            lock (_versionCoordinationGate)
            {
                RequireVersionControlReady(Role);
                if (_versionCoordinationScope is { EnrollmentClosed: false } scope &&
                    scope.Initiator == pending.Change.Initiator)
                {
                    scope.AdmittedOffer = pending.Change;
                    reason = WireVersionDeclineReason.None;
                }
                else
                {
                    reason = readLivePolicy() switch
                    {
                        VersionCoordinationPolicy.Disabled => WireVersionDeclineReason.PeerDisabled,
                        VersionCoordinationPolicy.Manual => WireVersionDeclineReason.ApprovalRequired,
                        _ => WireVersionDeclineReason.PeerNotEnrolled
                    };
                }
                _incomingVersionOffer = null;
            }

            using var timer = new CancellationTokenSource(ContractBindingTimeout, RuntimeContext.TimeProvider);
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(timer.Token, LifetimeToken);
            var phase = reason == WireVersionDeclineReason.None ? VersionCoordinationPhase.Enrolled : VersionCoordinationPhase.Declined;
            await SendVersionCoordinationAsync(new(phase, pending.Change, DeclineReason: reason), budget.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (LifetimeToken.IsCancellationRequested) { }
        catch (Exception error) when (EndsVersionControlDuringDrain(error))
        {
            await SettleDrainingVersionAsync().ConfigureAwait(false);
        }
        catch (Exception error)
        {
            NotifyDisconnected(error);
            throw;
        }
        finally
        {
            lock (_versionCoordinationGate)
            {
                if (ReferenceEquals(_incomingVersionOffer, pending))
                    _incomingVersionOffer = null;
            }
        }
    }

    private sealed class PendingVersionOffer(VersionCoordinationChange change)
    {
        internal VersionCoordinationChange Change { get; } = change;
        internal TaskCompletionSource EnrollmentChanged { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
