namespace SharpLink.Abstractions;

/// <summary>
/// Scheduling priority lane hint for Protocol v3 frames and multi-lane transports.
/// </summary>
/// <remarks>
/// Stream terminal frames (<c>StreamComplete</c>) must remain in the same FIFO lane
/// as their stream's <c>StreamData</c> frames to prevent out-of-order early EOF.
/// </remarks>
public enum RpcFramePriority : byte
{
    /// <summary>Connection-level control frames (Handshake, Ping/Pong, WindowUpdate, Cancel, GoAway).</summary>
    Control = 0,

    /// <summary>Unary responses prioritized ahead of outbound requests and bulk streams to prevent Peer RPC deadlocks.</summary>
    UnaryResponse = 1,

    /// <summary>Standard outbound RPC requests and OneWay messages.</summary>
    Request = 2,

    /// <summary>Bulk streaming payload frames and their ordered stream-completion frames.</summary>
    BulkStream = 3
}

/// <summary>
/// Optional capability interface for an <see cref="ITransportConnection"/> that supports
/// scatter-gather (vectored) batch writes without flattening multiple frames into a contiguous buffer.
/// </summary>
public interface IVectoredWriteTransport
{
    /// <summary>Writes an ordered sequence of frame buffers in a single vectored submission.</summary>
    /// <param name="segments">The ordered frame segments to transmit.</param>
    /// <param name="cancellationToken">Cancels the flush operation.</param>
    /// <returns>The flush outcome matching <see cref="PipeWriter.FlushAsync(CancellationToken)"/> semantics.</returns>
    ValueTask<FlushResult> WriteVectoredAsync(
        ReadOnlyMemory<ReadOnlyMemory<byte>> segments,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Optional priority-aware output for an <see cref="ITransportConnection"/> that delivers
/// complete frames to the peer in submission order across all lanes.
/// </summary>
/// <remarks>
/// The session chooses this capability ahead of <see cref="IVectoredWriteTransport"/> and
/// serializes all submissions. The receiver must observe that order through its single
/// <see cref="ITransportConnection.Input"/>, including across priority changes. A cancel can
/// depend on an earlier request and window update. A stream can depend on its opening request.
/// Independent physical streams need transport-level ordering before exposing this capability.
/// Completion must release all borrowed memory. A successful flush covers every submitted
/// frame. Failure, cancellation or completion of the output terminates the batch without retry.
/// </remarks>
public interface IMultiLaneTransport
{
    /// <summary>Writes a single frame onto the specified priority lane.</summary>
    /// <param name="priority">The priority lane hint.</param>
    /// <param name="frame">The complete encoded frame bytes.</param>
    /// <param name="cancellationToken">Cancels the flush operation.</param>
    /// <returns>The flush outcome matching <see cref="PipeWriter.FlushAsync(CancellationToken)"/> semantics.</returns>
    ValueTask<FlushResult> WriteLaneAsync(
        RpcFramePriority priority,
        ReadOnlyMemory<byte> frame,
        CancellationToken cancellationToken = default);

    /// <summary>Writes a batch of frame segments onto the specified priority lane.</summary>
    /// <param name="priority">The priority lane hint.</param>
    /// <param name="segments">The ordered frame segments to transmit on the lane.</param>
    /// <param name="cancellationToken">Cancels the flush operation.</param>
    /// <returns>The flush outcome matching <see cref="PipeWriter.FlushAsync(CancellationToken)"/> semantics.</returns>
    ValueTask<FlushResult> WriteLaneVectoredAsync(
        RpcFramePriority priority,
        ReadOnlyMemory<ReadOnlyMemory<byte>> segments,
        CancellationToken cancellationToken = default);
}
