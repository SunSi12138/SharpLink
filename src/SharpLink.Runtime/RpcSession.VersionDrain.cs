namespace SharpLink.Runtime;

internal sealed partial class RpcSession
{
    // A 4.0 server can emit GoAway ahead of an old inventory request or
    // version offer, yet rejects new control replies once it is draining.
    // A locally retired client has no such evidence about the peer.
    private volatile bool _receivedVersionGoAway;
    internal void ObserveVersionGoAway()
    {
        lock (_versionCoordinationGate)
        {
            _receivedVersionGoAway = true;
            if (_clientVoteAdmission is { Settling: true } receipt)
                receipt.Cancel();
        }
    }

    // Called at the phase cut, under _preparedBindingGate. Cancellation is
    // internal and asynchronous. A canceled receipt keeps only the identity
    // of the final operation, so a late answer can still be checked exactly.
    private void DrainPendingVersionReadsLocked()
    {
        _versionInventory?.Completion.TrySetCanceled();
        _schemaQuery?.Completion.TrySetCanceled();
        _versionTargetDeclaration?.Completion.TrySetCanceled();
    }

    private static SharpLinkException VersionControlDraining() =>
        new(SharpLinkErrorCode.Unavailable, "The physical Session is draining.");

    private void RequireVersionControlReady(RpcSessionRole role)
    {
        EnsureBindingRetirementPhase(role);
        if (ProtocolPhase != RpcSessionProtocolPhase.Ready)
            throw VersionControlDraining();
    }

    // The packet is checked synchronously by PrepareOutboundFrame before
    // SendPacketAndFlushAsync returns its receipt. Only a locally constructed
    // drain receipt receives this one-shot exception. No other concurrent
    // packet, including a positive reply of the same type, can borrow it.
    [ThreadStatic] private static IRpcByteBufferWriter? t_drainingControlReceipt;

    private bool IsDrainingClientControlReply(ProtocolV2FrameType type, IRpcByteBufferWriter packet)
    {
        if (!ReferenceEquals(t_drainingControlReceipt, packet))
            return false;
        t_drainingControlReceipt = null;
        return type == ContractBindingWire.InventoryReply ||
            (type == ContractBindingWire.Coordination && SupportsVersionCoordination);
    }

    private ValueTask SendDrainingControlReceiptAsync(IRpcByteBufferWriter packet, CancellationToken ct)
    {
        if (_receivedVersionGoAway)
        {
            RuntimeContext.Buffers.Return(packet);
            return ValueTask.CompletedTask;
        }
        var previous = t_drainingControlReceipt;
        t_drainingControlReceipt = packet;
        try { return SendPacketAndFlushAsync(packet, ct); }
        finally { t_drainingControlReceipt = previous; }
    }

    // Register only the bounded send, after any application policy or registry
    // work. GoAway closes this lane before emitting its own terminal frame.
    private async ValueTask SendServerVersionReplyAsync(ProtocolV2FrameType type, ulong operation,
        CancellationToken ct, WireVersionInventorySnapshot? inventory = null, SchemaInventoryResult? schema = null,
        WireVersionTargetDeclarationReply? declaration = null)
    {
        if (!TryBeginServerControlReply(type))
            return;
        try
        {
            // The reader may have been in a policy callback at the cut.
            // Reject without publishing any new inventory under the drain.
            if (ProtocolPhase == RpcSessionProtocolPhase.Draining)
            {
                if (declaration is { } observation)
                    declaration = observation with { Status = WireVersionTargetStatus.NotReady, Target = default };
                if (schema.HasValue)
                    schema = SchemaInventoryResult.Failure(SharpLinkErrorCode.Unavailable);
                if (inventory is not null)
                    inventory = new(inventory.Authority, inventory.PublisherEpoch, inventory.Revision,
                        WireVersionInventoryStatus.Unavailable, []);
            }
            if (declaration is { } target)
                await SendVersionTargetFrameAsync(operation, target.Declaration, target, ct).ConfigureAwait(false);
            else
                await SendVersionInventoryFrameAsync(type, operation, inventory, null, ct, schemaResult: schema)
                    .ConfigureAwait(false);
        }
        catch (Exception error)
        {
            NotifyDisconnected(error);
            throw;
        }
        finally { EndServerControlReply(type); }
    }
}
