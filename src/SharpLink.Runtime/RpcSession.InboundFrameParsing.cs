namespace SharpLink.Runtime;

internal sealed partial class RpcSession
{
    internal bool TryReadInboundFrame(
        ref ReadOnlySequence<byte> buffer,
        SharpLinkProtocolOptions localLimits,
        out ProtocolV2FrameHeader header,
        out ReadOnlySequence<byte> payload)
    {
        ArgumentNullException.ThrowIfNull(localLimits);

        while (true)
        {
            // Before negotiation completes, parsing uses the endpoint-local configured frame limit.
            // Once immutable negotiated options are published, every subsequent inbound frame uses the
            // Session limit while local metadata/error safety bounds remain unchanged.
            var negotiated = NegotiatedOptions;
            if (_peerTransport is { } reverse && reverse.TryForward(ref buffer, out var incomplete))
            {
                if (incomplete)
                {
                    header = default;
                    payload = default;
                    return false;
                }
                continue;
            }
            var read = negotiated is null
                ? ProtocolV2FrameParser.TryReadFrame(
                    ref buffer,
                    localLimits,
                    out header,
                    out payload)
                : ProtocolV2FrameParser.TryReadFrame(
                    ref buffer,
                    localLimits,
                    negotiated.MaxFramePayloadBytes,
                    out header,
                    out payload);
            if (!read)
                return false;
            // Negotiated reverse requests have already been forwarded to the
            // reverse server. A plain connection has no such demultiplexer.
            // Bind transactions have their own ID space and never enter this gate.
            if ((header.RequestId & 1) == 0 && ContractBindingWire.IsRequestFrame(header.Type) &&
                _transport is not ReversePeerTransport)
                throw new SharpLinkProtocolViolationException(ProtocolViolationReason.ProtocolState,
                    "A dialer request must use an odd request ID.");
            if (header.Type != ProtocolV2FrameType.SessionRefreshRequested)
                return true;

            // Session refresh is a connection-level administrative signal rather than an RPC
            // response. Dispatch it at the session boundary so every client topology shares the
            // same wire validation while its owner decides how to perform replacement.
            HandleSessionRefreshRequested(header, payload);
        }
    }
}
