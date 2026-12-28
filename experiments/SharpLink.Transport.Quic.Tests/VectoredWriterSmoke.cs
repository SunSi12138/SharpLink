namespace SharpLink.Transport.Quic.Tests;

internal static class VectoredWriterSmoke
{
    internal static async Task VerifyAsync()
    {
        ReadOnlyMemory<byte>[] batch = [new byte[] { 1, 2 }, default, new byte[] { 3 }];
        using var stream = new ProbeStream();
        var writer = new QuicSessionConnection.SessionWriter(stream);
        var write = writer.WriteVectoredAsync(batch);
        if (write.IsCompleted || writer.UnflushedBytes != 3 ||
            stream.Buffers.Count != 1 || !stream.Buffers[0].Equals(batch[0]))
            throw new InvalidDataException("First QUIC segment was copied, skipped or not retained.");

        try
        {
            await writer.WriteVectoredAsync(batch);
            throw new InvalidDataException("Accepted overlapping QUIC batches.");
        }
        catch (InvalidOperationException)
        {
        }

        stream.Release.TrySetResult();
        var result = await write;
        if (result.IsCanceled || result.IsCompleted || writer.UnflushedBytes != 0 ||
            stream.Buffers.Count != 2 || !stream.Buffers[1].Equals(batch[2]) ||
            stream.Tokens[0] != stream.Tokens[1] || writer.RetainedBufferCapacityForTests != 0)
            throw new InvalidDataException("QUIC vector order, cancellation scope or cleanup failed.");
        writer.Complete();

        using var stopping = new ProbeStream();
        var stoppedWriter = new QuicSessionConnection.SessionWriter(stopping);
        var interrupted = stoppedWriter.WriteVectoredAsync(batch);
        stoppedWriter.Complete();
        stopping.Release.TrySetResult();
        if (!(await interrupted).IsCanceled || stopping.Buffers.Count != 1 || stoppedWriter.UnflushedBytes != 0)
            throw new InvalidDataException("QUIC shutdown replayed or retained a partial vector.");
    }

    private sealed class ProbeStream : MemoryStream
    {
        internal List<ReadOnlyMemory<byte>> Buffers { get; } = [];
        internal List<CancellationToken> Tokens { get; } = [];
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Buffers.Add(buffer);
            Tokens.Add(cancellationToken);
            return new ValueTask(Release.Task);
        }
    }
}
