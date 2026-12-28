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
/// Optional capability interface for an <see cref="ITransportConnection"/> that exposes
/// multiple transport-level priority lanes (for example, dedicated QUIC streams for control/unary vs bulk streams).
/// </summary>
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
