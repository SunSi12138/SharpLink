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
    /// Pre-cancellation and validation errors leave the writer untouched. Once submission starts,
    /// failure or cancellation is terminal. The buffered path completes the writer with an error
    /// to prevent ordinary disposal from replaying a partially delivered batch.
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
        return WriteBufferedAsync(output, segments, cancellationToken);
    }

    private static async ValueTask<FlushResult> WriteBufferedAsync(PipeWriter output,
        ReadOnlyMemory<ReadOnlyMemory<byte>> segments, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        FlushResult result;
        try
        {
            for (var i = 0; i < segments.Length; i++)
            {
                var segment = segments.Span[i];
                if (!segment.IsEmpty) output.Write(segment.Span);
            }
            result = await output.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            await DiscardAsync(output, error).ConfigureAwait(false);
            throw;
        }
        if (result.IsCanceled || result.IsCompleted)
            await DiscardAsync(output, result.IsCanceled
                ? new OperationCanceledException(cancellationToken)
                : new System.IO.IOException("Transport closed during the batch.")).ConfigureAwait(false);
        return result;
    }

    private static async ValueTask DiscardAsync(PipeWriter output, Exception error)
    {
        // Stream writers may still buffer a prefix that reached the wire.
        // Normal disposal would flush it again. The sole producer has joined
        // the write, so it is now safe to discard any uncertain bytes.
        try { await output.CompleteAsync(error).ConfigureAwait(false); }
        catch (Exception) { /* Preserve the original submission outcome. */ }
    }
}
