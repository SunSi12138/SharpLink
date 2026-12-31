namespace SharpLink.Abstractions;

/// <summary>
/// Identifies which side initiated the underlying transport connection.
/// Either role can initiate RPCs when negotiated. Protocol v4 identifies the
/// initiating direction in each frame. Each direction numbers requests from one.
/// </summary>
public enum PeerTransportRole : byte
{
    /// <summary>Initiated the outbound transport connection. Protocol v4 origin is zero.</summary>
    Dialer = 0,
    /// <summary>Accepted the inbound transport connection. Protocol v4 origin is one.</summary>
    Listener = 1
}

/// <summary>Lifecycle state of a symmetric Peer RPC session.</summary>
public enum PeerSessionState : byte
{
    /// <summary>Session is completing its handshake.</summary>
    Connecting = 0,
    /// <summary>Session is active and accepting RPC traffic.</summary>
    Active = 1,
    /// <summary>GoAway has been initiated; in-flight calls are draining while new requests are rejected.</summary>
    Draining = 2,
    /// <summary>Session has closed and released its resources.</summary>
    Closed = 3
}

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

/// <summary>
/// Represents one physical peer session with negotiated RPC directions.
/// </summary>
public interface IPeerSession : IAsyncDisposable
{
    /// <summary>Gets the unique identifier of this physical session.</summary>
    string SessionId { get; }

    /// <summary>Gets the authenticated peer identity used for targeted reverse addressing, if available.</summary>
    string? PeerId { get; }

    /// <summary>Gets the connection establishment role of this endpoint.</summary>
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
    /// Starts graceful shutdown and waits for in-flight work to drain.
    /// </summary>
    /// <remarks>
    /// Protocol v4 carries only the last accepted request number in each direction.
    /// Use the default reason and a null message with a Protocol v4 node.
    /// Cancellation before admission leaves the session active. Later cancellation
    /// stops only this caller's wait for the shared drain.
    /// </remarks>
    /// <exception cref="NotSupportedException">A Protocol v4 node was given a custom reason or message.</exception>
    ValueTask InitiateGoAwayAsync(
        SharpLinkErrorCode reason = SharpLinkErrorCode.Unavailable,
        string? message = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Tracks authenticated connected peers on a listener so callers can address a specific peer
/// or peer sub-pool for reverse RPC without cross-peer traffic leakage.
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
