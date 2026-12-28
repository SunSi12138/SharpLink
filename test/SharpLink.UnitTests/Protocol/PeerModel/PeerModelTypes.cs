namespace SharpLink.UnitTests.Protocol;

// Protocol fixtures for the pipe-based peer model. The product dispatches through
// generated services and uses RpcSession for GoAway and stream processing.

/// <summary>Payload for a symmetric Protocol v3 <c>GoAway</c> control frame (RFC-002 §3.3).</summary>
/// <param name="LastAcceptedPeerRequestId">The highest peer-initiated RequestId accepted before draining.</param>
/// <param name="Reason">Machine-readable reason for draining the session.</param>
/// <param name="DiagnosticMessage">Optional human-readable diagnostic summary.</param>
internal readonly record struct PeerGoAwayFrame(
    ulong LastAcceptedPeerRequestId,
    SharpLinkErrorCode Reason,
    string? DiagnosticMessage = null);

/// <summary>Context passed to an inbound Peer RPC route handler.</summary>
/// <param name="RequestId">The peer-assigned RequestId (strictly verified for parity).</param>
/// <param name="RouteId">The resolved 8-byte generational route handle.</param>
/// <param name="Payload">The request payload bytes.</param>
/// <param name="Session">The symmetric peer session that received the call (enabling reverse callbacks).</param>
/// <param name="CancellationToken">Cancellation token tied to the request and session lifetime.</param>
internal readonly record struct PeerInboundCallContext(
    ulong RequestId,
    RpcRouteId RouteId,
    ReadOnlyMemory<byte> Payload,
    IRawPeerSession Session,
    CancellationToken CancellationToken);

/// <summary>Delegate executed when a symmetric Peer RPC session dispatches an inbound route.</summary>
/// <param name="context">The inbound call context including reverse-callback access to <see cref="IRawPeerSession"/>.</param>
/// <returns>The encoded response payload bytes.</returns>
internal delegate ValueTask<ReadOnlyMemory<byte>> PeerServiceHandler(PeerInboundCallContext context);
