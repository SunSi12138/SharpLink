using System.Net;

namespace SharpLink.Abstractions;

/// <summary>Describes the current outcome of an intercepted call.</summary>
public enum SharpLinkInvocationStatus : byte
{
    /// <summary>The call has not completed.</summary>
    Pending,
    /// <summary>The call completed successfully.</summary>
    Succeeded,
    /// <summary>The call failed.</summary>
    Failed,
    /// <summary>The call was cancelled locally or remotely.</summary>
    Cancelled
}

/// <summary>Contains server-side call identity, peer data, authentication, and completion state.</summary>
public sealed class SharpLinkServerInvocationContext : SharpLinkCallContextSnapshot
{
    internal SharpLinkServerInvocationContext(
        RpcMethodDescriptor method,
        long requestId,
        string connectionId,
        EndPoint? localEndPoint,
        EndPoint? remoteEndPoint,
        SharpLinkAuthenticationContext? authentication,
        RpcDeadline deadline,
        TimeProvider deadlineTimeProvider,
        SharpLinkMetadata? metadata,
        CancellationToken cancellationToken)
        : base(connectionId, authentication, deadline, deadlineTimeProvider, metadata)
    {
        Method = method;
        RequestId = requestId;
        LocalEndPoint = localEndPoint;
        RemoteEndPoint = remoteEndPoint;
        CancellationToken = cancellationToken;
    }

    /// <summary>Gets generated method metadata.</summary>
    public RpcMethodDescriptor Method { get; }
    /// <summary>Gets the request identifier.</summary>
    public long RequestId { get; }
    /// <summary>Gets the transport connection identifier.</summary>
    public string ConnectionId => SessionId;
    /// <summary>Gets the local transport endpoint when available.</summary>
    public EndPoint? LocalEndPoint { get; }
    /// <summary>Gets the remote transport endpoint when available.</summary>
    public EndPoint? RemoteEndPoint { get; }
    /// <summary>Gets the server call cancellation token.</summary>
    public CancellationToken CancellationToken { get; }
    /// <summary>Gets the current completion status.</summary>
    public SharpLinkInvocationStatus Status { get; internal set; }
    /// <summary>Gets the structured error code after a failed call.</summary>
    public SharpLinkErrorCode? ErrorCode { get; internal set; }
    /// <summary>Gets the failure after a failed call.</summary>
    public Exception? Exception { get; internal set; }
    /// <summary>Gets elapsed time after the pipeline completes.</summary>
    public TimeSpan Elapsed { get; internal set; }
}

/// <summary>Maps service exceptions to status and messages safe to return over the wire.</summary>
public interface IRpcExceptionMapper
{
    /// <summary>Maps one service exception for one server invocation.</summary>
    SharpLinkException Map(Exception exception, SharpLinkServerInvocationContext context);
}
