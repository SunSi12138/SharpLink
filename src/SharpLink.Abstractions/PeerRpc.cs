namespace SharpLink.Abstractions;

/// <summary>
/// Identifies which side initiated the underlying transport connection.
/// In SharpLink 4.0 Peer RPC (RFC-002), transport role is decoupled from Caller/Callee:
/// it solely governs connection dialing and RequestId odd/even parity.
/// </summary>
public enum PeerTransportRole : byte
{
    /// <summary>Initiated the outbound transport connection; allocates odd RequestIds (1, 3, 5, ...).</summary>
    Dialer = 0,
    /// <summary>Accepted the inbound transport connection; allocates even RequestIds (2, 4, 6, ...).</summary>
    Listener = 1
}

/// <summary>Lifecycle state of a symmetric Peer RPC session.</summary>
public enum PeerSessionState : byte
{
    /// <summary>Session is completing Protocol v3 handshake.</summary>
    Connecting = 0,
    /// <summary>Session is active and accepting RPC traffic.</summary>
    Active = 1,
    /// <summary>GoAway has been initiated; in-flight calls are draining while new requests are rejected.</summary>
    Draining = 2,
    /// <summary>Session has closed and released its resources.</summary>
    Closed = 3
}

/// <summary>Payload for a symmetric Protocol v3 <c>GoAway</c> control frame (RFC-002 §3.3).</summary>
/// <param name="LastAcceptedPeerRequestId">The highest peer-initiated RequestId accepted before draining.</param>
/// <param name="Reason">Machine-readable reason for draining the session.</param>
/// <param name="DiagnosticMessage">Optional human-readable diagnostic summary.</param>
internal readonly record struct PeerGoAwayFrame(
    ulong LastAcceptedPeerRequestId,
    SharpLinkErrorCode Reason,
    string? DiagnosticMessage = null);

/// <summary>Protocol access for callers that already hold a route bound on this connection.</summary>
internal interface IRawPeerSession : IPeerSession
{
    /// <summary>
    /// Invokes a bound remote route on this exact physical peer session without cross-peer load balancing.
    /// </summary>
    ValueTask<ReadOnlyMemory<byte>> InvokeRawAsync(
        RpcRouteId routeId,
        ReadOnlyMemory<byte> requestPayload,
        RpcFramePriority priority = RpcFramePriority.Request,
        CancellationToken cancellationToken = default);
}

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

/// <summary>
/// Represents one connected physical peer capable of symmetric bidirectional RPC (RFC-002).
/// </summary>
public interface IPeerSession : IAsyncDisposable
{
    /// <summary>Gets the unique identifier of this physical session.</summary>
    string SessionId { get; }

    /// <summary>Gets the authenticated peer identity used for targeted reverse addressing, if available.</summary>
    string? PeerId { get; }

    /// <summary>Gets the transport role (Dialer or Listener) governing RequestId parity.</summary>
    PeerTransportRole TransportRole { get; }

    /// <summary>Gets the current lifecycle state of the session.</summary>
    PeerSessionState State { get; }

    /// <summary>Gets whether symmetric bidirectional RPC was negotiated for this session.</summary>
    bool IsBidirectionalEnabled { get; }

    /// <summary>Returns a generated proxy pinned to this physical peer.</summary>
    /// <typeparam name="TContract">A generated service contract.</typeparam>
    /// <returns>The contract implementation that sends requests to this session only.</returns>
    TContract GetProxy<TContract>() where TContract : IService
        => throw new NotSupportedException("This session has no generated proxy provider.");

    /// <summary>
    /// Initiates symmetric graceful shutdown (<c>GoAway</c>), stopping new requests while draining in-flight calls in both directions.
    /// </summary>
    ValueTask InitiateGoAwayAsync(
        SharpLinkErrorCode reason = SharpLinkErrorCode.Unavailable,
        string? message = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Tracks authenticated connected peers on a listener so callers can address a specific peer
/// or peer sub-pool for reverse RPC without cross-peer traffic leakage (RFC-002 §2.2).
/// </summary>
public interface ISharpLinkPeerRegistry
{
    /// <summary>Gets the total number of active connected peer sessions across all peer identities.</summary>
    int ActiveSessionCount { get; }

    /// <summary>Gets the number of distinct peer identities currently connected.</summary>
    int ActivePeerCount { get; }

    /// <summary>Finds the active physical session with exactly this session identifier.</summary>
    bool TryGetSessionById(string sessionId, out IPeerSession? session)
    {
        session = null;
        return false;
    }

    /// <summary>Attempts to select an active session belonging to <paramref name="peerId"/>.</summary>
    bool TryGetSession(string peerId, out IPeerSession? session);

    /// <summary>Returns a snapshot of all active sessions belonging to <paramref name="peerId"/>.</summary>
    IReadOnlyList<IPeerSession> GetSessions(string peerId);
}
