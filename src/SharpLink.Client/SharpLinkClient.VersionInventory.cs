namespace SharpLink.Client;

internal sealed partial class SharpLinkClient
{
    internal SharpLinkVersionInventory ReadLocalVersionInventory()
        => _assemblyRegistry.CaptureVersionInventory(default, int.MaxValue).ToVersionInventory(remote: false);

    // Once the server has published the bootstrap manifest it can query this
    // session or offer a version transition, even before our last BindAck.
    private ValueTask HandleServerVersionControlAsync(RpcSession session, ProtocolV2FrameHeader header,
        ReadOnlySequence<byte> payload, CancellationToken ct)
    {
        if (header.Type == ContractBindingWire.InventoryQuery)
            return HandleVersionInventoryAsync(session, header.RequestId,
                ContractBindingWire.ReadInventoryQueryAuthority(payload), ct);

        // Offer enrollment can require a published connection. Neither reader
        // may wait for that decision before processing the next frame.
        if (session.OnVersionCoordination(header.RequestId, payload, () => VersionCoordinationMode) is { } offer)
        {
            if (session.ProtocolPhase == RpcSessionProtocolPhase.Draining)
                return new ValueTask(offer);
            TrackFrameworkTask(offer, "NStudyOfferAdmission");
        }
        return ValueTask.CompletedTask;
    }

    private async ValueTask HandleVersionInventoryAsync(RpcSession session, ulong operation,
        VersionSessionAuthority authority, CancellationToken ct)
    {
        session.ValidateVersionInventoryQueryAuthority(authority);
        var snapshot = _assemblyRegistry.CaptureVersionInventory(authority, session.VersionInventoryReplyCapacity);
        using var timer = new CancellationTokenSource(RpcSession.ContractBindingTimeout, _runtimeContext.TimeProvider);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct, timer.Token);
        await session.SendClientInventoryReplyAsync(operation, snapshot, budget.Token).ConfigureAwait(false);
    }
}
