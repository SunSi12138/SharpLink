namespace SharpLink.Client;

internal sealed partial class SharpLinkClient
{
    internal SharpLinkVersionInventory ReadLocalVersionInventory()
        => _assemblyRegistry.CaptureVersionInventory(default, int.MaxValue).ToVersionInventory(remote: false);

    private async ValueTask HandleVersionInventoryAsync(RpcSession session, ulong operation,
        VersionSessionAuthority authority, CancellationToken ct)
    {
        session.ValidateVersionInventoryQueryAuthority(authority);
        var snapshot = _assemblyRegistry.CaptureVersionInventory(authority,
            ContractBindingWire.GetInventoryCapacity(session.NegotiatedMaxFramePayloadBytes));
        using var timer = new CancellationTokenSource(RpcSession.ContractBindingTimeout, _runtimeContext.TimeProvider);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct, timer.Token);
        await session.SendVersionInventoryReplyAsync(operation, snapshot, budget.Token).ConfigureAwait(false);
    }
}
