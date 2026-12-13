namespace SharpLink.Runtime;

internal static class VersionCoordinationProjection
{
    internal static VersionCoordinationPolicy ToMode(SharpLinkVersionCoordinationMode mode)
        => mode switch
        {
            SharpLinkVersionCoordinationMode.Disabled => VersionCoordinationPolicy.Disabled,
            SharpLinkVersionCoordinationMode.Manual => VersionCoordinationPolicy.Manual,
            SharpLinkVersionCoordinationMode.Automatic => VersionCoordinationPolicy.Automatic,
            _ => throw new ArgumentOutOfRangeException(nameof(mode))
        };

    internal static WireVersionInitiator ToInitiator(SharpLinkVersionInitiator initiator)
        => initiator switch
        {
            SharpLinkVersionInitiator.Client => WireVersionInitiator.Client,
            SharpLinkVersionInitiator.Server => WireVersionInitiator.Server,
            _ => throw new ArgumentOutOfRangeException(nameof(initiator))
        };

    internal static Func<VersionCoordinationChange, CancellationToken, ValueTask<SharpLinkVersionDecision>>? ToApproval(
        Func<SharpLinkVersionChange, CancellationToken, ValueTask<SharpLinkVersionDecision>>? approval)
        => approval is null ? null : (change, ct) => approval(ToChange(change), ct);

    internal static Func<VersionCoordinationChange, CancellationToken, ValueTask<SharpLinkVersionDecision>>? AdaptApproval(
        Func<VersionCoordinationChange, CancellationToken, ValueTask<bool>>? approval)
        => approval is null ? null : async (change, ct) => await approval(change, ct).ConfigureAwait(false)
            ? SharpLinkVersionDecision.Approve : SharpLinkVersionDecision.Reject;

    internal static Func<VersionNotice, CancellationToken, ValueTask> ToObserver(
        Func<SharpLinkVersionChangeNotice, CancellationToken, ValueTask> observer)
    {
        ArgumentNullException.ThrowIfNull(observer);
        return (notice, ct) => observer(new(
            notice.Kind == VersionNoticeKind.Declined && notice.DeclineReason == WireVersionDeclineReason.PolicyDeferred
                ? SharpLinkVersionChangeStage.Deferred : ToStage(notice.Kind), ToChange(notice.Change),
            notice.LocalPublicationOccurred, ToDeclineReason(notice.DeclineReason)), ct);
    }

    internal static SharpLinkVersionChange ToChange(VersionCoordinationChange change)
        => new(change.Id, WireVersionInventorySnapshot.ToVersionSession(change.Authority),
            change.Initiator == WireVersionInitiator.Client ? SharpLinkVersionInitiator.Client : SharpLinkVersionInitiator.Server,
            ToRegistration(change.Contract, change.Hash, change.Original),
            ToRegistration(change.Contract, change.Hash, change.Target));

    internal static SharpLinkVersionRegistration ToRegistration(long contract, RpcHash128 hash, VersionTarget target)
        => new(contract, hash, target.Registration, target.Publication);

    internal static SharpLinkVersionDeclineReason ToDeclineReason(WireVersionDeclineReason reason)
        => reason switch
        {
            WireVersionDeclineReason.None => SharpLinkVersionDeclineReason.None,
            WireVersionDeclineReason.Policy => SharpLinkVersionDeclineReason.Policy,
            WireVersionDeclineReason.LocalAssetMissing => SharpLinkVersionDeclineReason.MissingLocalRegistration,
            WireVersionDeclineReason.LocalAssetIncompatible => SharpLinkVersionDeclineReason.IncompatibleLocalRegistration,
            WireVersionDeclineReason.SourceUnavailable => SharpLinkVersionDeclineReason.SourceUnavailable,
            WireVersionDeclineReason.CandidateChanged => SharpLinkVersionDeclineReason.CandidateChanged,
            WireVersionDeclineReason.PeerDisabled => SharpLinkVersionDeclineReason.PeerDisabled,
            WireVersionDeclineReason.ApprovalRequired => SharpLinkVersionDeclineReason.ApprovalRequired,
            WireVersionDeclineReason.PeerNotEnrolled => SharpLinkVersionDeclineReason.PeerNotEnrolled,
            WireVersionDeclineReason.PolicyDeferred => SharpLinkVersionDeclineReason.PolicyDeferred,
            _ => throw new ArgumentOutOfRangeException(nameof(reason))
        };

    internal static WireVersionDeclineReason FromNonApproval(SharpLinkVersionDecision decision)
        => decision == SharpLinkVersionDecision.Defer ? WireVersionDeclineReason.PolicyDeferred : WireVersionDeclineReason.Policy;

    internal static SharpLinkVersionDeclarationResult ToDeclaration(WireVersionTargetDeclarationReply reply)
    {
        var declaration = reply.Declaration;
        var status = reply.Status switch
        {
            WireVersionTargetStatus.Missing => SharpLinkVersionDeclarationStatus.Missing,
            WireVersionTargetStatus.Incompatible => SharpLinkVersionDeclarationStatus.Incompatible,
            WireVersionTargetStatus.Disabled => SharpLinkVersionDeclarationStatus.Disabled,
            WireVersionTargetStatus.ApprovalRequired => SharpLinkVersionDeclarationStatus.ApprovalRequired,
            WireVersionTargetStatus.NotReady => SharpLinkVersionDeclarationStatus.NotReady,
            WireVersionTargetStatus.Observed => SharpLinkVersionDeclarationStatus.Observed,
            _ => throw new ArgumentOutOfRangeException(nameof(reply))
        };
        return new(WireVersionInventorySnapshot.ToVersionSession(reply.Authority),
            ToRegistration(declaration.Contract, declaration.Hash, declaration.Local), status,
            status == SharpLinkVersionDeclarationStatus.Observed
                ? ToRegistration(declaration.Contract, declaration.Hash, reply.Target)
                : null);
    }

    private static SharpLinkVersionChangeStage ToStage(VersionNoticeKind kind)
        => kind switch
        {
            VersionNoticeKind.Proposed => SharpLinkVersionChangeStage.Proposed,
            VersionNoticeKind.Published => SharpLinkVersionChangeStage.Published,
            VersionNoticeKind.Completed => SharpLinkVersionChangeStage.Completed,
            VersionNoticeKind.Declined => SharpLinkVersionChangeStage.Declined,
            VersionNoticeKind.Failed => SharpLinkVersionChangeStage.Failed,
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
}
