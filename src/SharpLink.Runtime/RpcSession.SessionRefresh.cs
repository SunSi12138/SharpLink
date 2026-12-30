namespace SharpLink.Runtime;

internal sealed partial class RpcSession
{
    internal event Action<ProtocolV2SessionRefreshRequested>? SessionRefreshRequested;

    // The handshake reader can consume catch-up frames while waiting for
    // BindAck. It hands the input to the normal reader only after the owner
    // subscribes. These readers never overlap, including on replacement dials.
    private sealed class BootstrapRefresh(ProtocolV2SessionRefreshRequested request)
    {
        internal ProtocolV2SessionRefreshRequested Request = request;
    }

    private BootstrapRefresh? _bootstrapRefresh;

    internal ProtocolV2SessionRefreshRequested? TakeBootstrapRefresh()
    {
        var pending = _bootstrapRefresh;
        _bootstrapRefresh = null;
        return pending?.Request;
    }

    internal bool SupportsSessionRefreshReplacement
        => _transport is not (AnonymousPipeTransportConnection or ReversePeerTransport);

    private void HandleSessionRefreshRequested(
        in ProtocolV2FrameHeader header,
        ReadOnlySequence<byte> payload)
    {
        EnsureInboundFrameAllowed(header.Type);
        if (Role != RpcSessionRole.Client)
        {
            throw new SharpLinkProtocolViolationException(
                ProtocolViolationReason.ProtocolState,
                "SessionRefreshRequested is valid only from a server to a client.");
        }
        if ((NegotiatedCapabilities & ProtocolV2Capabilities.SessionRefresh) == 0)
        {
            throw new SharpLinkProtocolViolationException(
                ProtocolViolationReason.ProtocolState,
                "SessionRefreshRequested requires the negotiated SessionRefresh capability.");
        }
        if (header.RequestId != 0 || header.Flags != ProtocolV2FrameFlags.None)
            throw ProtocolV2FrameParser.Violation("SessionRefreshRequested must be an unflagged connection-level frame.");

        var request = ProtocolV2PayloadCodec.ReadSessionRefreshRequested(payload);
        // This frame is consumed inside TryReadInboundFrame rather than returned to the
        // receive loop, so account for it here exactly once before notifying its owner.
        SharpLinkTelemetry.RecordReceivedBytes(ProtocolV3Constants.HeaderBytes + payload.Length);
        MarkActive();
        if (SessionRefreshRequested is { } notify)
        {
            notify(request);
            return;
        }

        // Keep only one intent per physical session. Generations are
        // comparable only within the same server instance.
        if (_bootstrapRefresh is not { } pending)
            _bootstrapRefresh = new(request);
        else if (pending.Request.ServerInstanceId != request.ServerInstanceId ||
                 pending.Request.DesiredGeneration < request.DesiredGeneration)
            pending.Request = request;
    }
}
