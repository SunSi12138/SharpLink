namespace SharpLink.Runtime;

internal sealed partial class RpcSession
{
    private ReversePeerTransport? _peerTransport;
    private ContractBind[]? _localPeerContracts;

    internal PeerDeadlinePropagation? PeerDeadlines { get; set; }

    internal bool SupportsPeerRpc => _localPeerContracts is not null;

    internal PeerTransportRole TransportRole
        => _transport is ReversePeerTransport reverse
            ? reverse.Physical.TransportRole
            : Role == RpcSessionRole.Client ? PeerTransportRole.Dialer : PeerTransportRole.Listener;

    internal ContractBind[] PeerContracts { get; set; } = [];
    internal ContractBind[] GetPeerContractSummary() => _localPeerContracts ?? [];

    internal void OfferPeerRpc(ContractBind[] localContracts)
    {
        if (_transport is ReversePeerTransport)
            throw new InvalidOperationException("A reverse session cannot start a nested peer handshake.");
        _localPeerContracts = localContracts;
    }

    // Only after both the ordinary authenticated handshake and bootstrap manifest have
    // completed. The physical read loop has not yet consumed any post-bootstrap traffic.
    internal ReversePeerTransport? OpenReverseTransport()
    {
        if ((NegotiatedCapabilities & ProtocolV2Capabilities.PeerBidirectionalRpc) == 0)
            return null;
        if (!SupportsPeerRpc || _peerTransport is not null)
            throw new InvalidOperationException("Peer RPC was not offered or was already opened.");
        return _peerTransport = new ReversePeerTransport(this);
    }

    // The reverse session has already validated and compressed the frame. Forward the
    // encoded bytes once to the real pump, retaining its capacity and flush guarantees.
    internal async ValueTask ForwardPeerFrameAsync(ReadOnlyMemory<byte> source, CancellationToken ct)
    {
        var pump = GetOrCreateActivePump();
        var packet = RentFrameWriter();
        try
        {
            packet.Write(source.Span);
            ReversePeerTransport.EncodeDirection(packet.WrittenSpan);
        }
        catch (Exception error)
        {
            ReturnUnpublishedFrame(packet, error);
            throw;
        }

        var flushed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var frame = CreateFrameOrReturn(packet, forceFlush: true, flushCompletion: flushed);
        var result = await pump.EnqueueAsync(frame, ct, forwarded: true).ConfigureAwait(false);
        if (result != SendEnqueueResult.Accepted)
            throw CreateSendEnqueueFailure(result);
        await flushed.Task.ConfigureAwait(false);
    }
}
