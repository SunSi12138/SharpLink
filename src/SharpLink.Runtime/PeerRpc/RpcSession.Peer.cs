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
    internal ValueTask ForwardPeerFrameAsync(ReadOnlyMemory<byte> source, CancellationToken ct)
    {
        try { return ForwardPeerFrame(source, ct); }
        catch (Exception error) { return ValueTask.FromException(error); }
    }

    private ValueTask ForwardPeerFrame(ReadOnlyMemory<byte> source, CancellationToken ct)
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
        var admission = pump.EnqueueAsync(frame, ct, forwarded: true);
        if (!admission.IsCompletedSuccessfully)
            return AwaitPeerAdmissionAndFlushAsync(admission, flushed.Task);

        // A different lane can wake the reverse pump before a continuation
        // of this flush runs. Let it see the physical receipt immediately so
        // that a busy reply lane cannot delay the stream or its flush marker.
        var result = admission.Result;
        return result == SendEnqueueResult.Accepted
            ? new ValueTask(flushed.Task)
            : ValueTask.FromException(CreateSendEnqueueFailure(result));
    }

    private async ValueTask AwaitPeerAdmissionAndFlushAsync(ValueTask<SendEnqueueResult> admission, Task flushed)
    {
        var result = await admission.ConfigureAwait(false);
        if (result != SendEnqueueResult.Accepted)
            throw CreateSendEnqueueFailure(result);
        await flushed.ConfigureAwait(false);
    }
}
