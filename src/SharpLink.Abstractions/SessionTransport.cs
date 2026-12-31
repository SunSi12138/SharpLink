namespace SharpLink.Abstractions;

/// <summary>A session carrier that shares a physical connection with independent sibling sessions.</summary>
public interface IMultiplexedSessionTransport : ITransportConnection
{
    /// <summary>Local identity of the physical owner, shared by all siblings on this side.</summary>
    Guid PhysicalConnectionId { get; }

    /// <summary>Aborts only this session. The caller must still dispose its lease.</summary>
    void Abort();
}

/// <summary>Optional write half-close. The caller serializes this with writes and drains the protocol first.</summary>
public interface IHalfCloseTransport
{
    /// <summary>Completes the sending direction after previously submitted writes. Reads remain valid.</summary>
    ValueTask CompleteWritesAsync(CancellationToken cancellationToken = default);
}

/// <summary>Ordered submission for carriers with optional vector support.</summary>
public static class SessionTransport
{
    /// <summary>
    /// Validates the entire batch before the first write. The sole writer retains every segment until completion.
    /// A failed or cancelled submission is terminal and must never be replayed on the connection.
    /// </summary>
    public static ValueTask<FlushResult> WriteBatchAsync(this ITransportConnection transport,
        ReadOnlyMemory<ReadOnlyMemory<byte>> segments, int maxBytes, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytes);
        cancellationToken.ThrowIfCancellationRequested();
        var remaining = maxBytes;
        foreach (var segment in segments.Span)
        {
            if (segment.Length > remaining)
                throw new SharpLinkException(SharpLinkErrorCode.ResourceExhausted, "Transport batch exceeds its byte limit.");
            remaining -= segment.Length;
        }
        if (remaining == maxBytes) return new(new FlushResult(false, false));
        var output = transport.Output;
        if (output.CanGetUnflushedBytes && output.UnflushedBytes != 0)
            throw new InvalidOperationException("Flush prior pipe writes before submitting a batch.");
        if (transport is IVectoredWriteTransport vectors)
            return vectors.WriteVectoredAsync(segments, cancellationToken);
        foreach (var segment in segments.Span)
            if (!segment.IsEmpty) output.Write(segment.Span);
        return output.FlushAsync(cancellationToken);
    }
}
