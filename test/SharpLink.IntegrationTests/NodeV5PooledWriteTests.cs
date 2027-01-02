using System.IO.Pipelines;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    public async Task WriterBatchesSplitAndContiguousFramesWithoutReturningPendingBuffers()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var pipe = new Pipe(new PipeOptions(pauseWriterThreshold: 1, resumeWriterThreshold: 1));
        var writer = new PeerWriter(pipe.Writer, new(), 8192);
        var pool = new CountingPayloadPool();
        Task Send(int id, int size)
        {
            var buffer = pool.Rent(size);
            buffer.GetSpan(size)[..size].Fill((byte)id);
            buffer.Advance(size);
            using var owner = new PeerPayload(pool, buffer);
            Check(PeerPayload.ShouldRetain(buffer), "A well-filled writer should be eligible for retention.");
            return writer.Send(new(PeerOp.Request, 0, id, new byte[18], owner));
        }

        var first = Send(1, 375);
        var middle = writer.Send(new(PeerOp.Request, 0, 2, new byte[18]));
        var last = Send(3, 901);
        var direct = Send(4, 6001);
        const int batchBytes = 3 * 34 + 375 + 901;
        var pump = writer.RunAsync(ct);
        var read = await pipe.Reader.ReadAsync(ct);
        Check(read.Buffer.Length == batchBytes && writer.ResidentBytes == batchBytes + 34 + 6001 &&
            pool.Returns == 0 && !first.IsCompleted && !middle.IsCompleted && !last.IsCompleted,
            "A split frame ended a ready batch or returned its buffer before flush.");
        var bytes = read.Buffer.ToArray();
        int offset = 0;
        foreach (var (id, size) in new[] { (1, 375), (2, 0), (3, 901) })
        {
            Check(BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(offset + 4)) == size + 18 &&
                BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(offset + 8)) == id &&
                !bytes.AsSpan(offset + 34, size).ContainsAnyExcept((byte)id),
                "A split frame was duplicated, truncated or placed out of order.");
            offset += size + 34;
        }
        pipe.Reader.AdvanceTo(read.Buffer.End);
        await Task.WhenAll(first, middle, last).WaitAsync(ct);
        read = await pipe.Reader.ReadAsync(ct);
        Check(pool.Returns == 2 && !direct.IsCompleted && writer.ResidentBytes == 6001 + 34 &&
            read.Buffer.Length == 6001 + 34 && !read.Buffer.ToArray().AsSpan(34).ContainsAnyExcept((byte)4),
            "A large tail did not remain independent of the preceding batch.");
        pipe.Reader.AdvanceTo(read.Buffer.End);
        await direct.WaitAsync(ct);
        Check(pool.Returns == 3 && writer.ResidentBytes == 0, "Not all physical writes released their leases.");
        await guard.CancelAsync();
        await ExpectAsync<OperationCanceledException>(() => pump, _ => true);
        await pipe.Writer.CompleteAsync();
        await pipe.Reader.CompleteAsync();
    }

    [Test]
    public async Task WriterKeepsSharedPayloadAcrossWithdrawalAndFailedBatch()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var pipe = new Pipe(new PipeOptions(pauseWriterThreshold: 1, resumeWriterThreshold: 1));
        var writer = new PeerWriter(pipe.Writer, new(), 1024);
        var pool = new CountingPayloadPool();
        var buffer = pool.Rent(600);
        buffer.GetSpan(600)[..600].Fill(83);
        buffer.Advance(600);
        var shared = new PeerPayload(pool, buffer);
        var withdrawn = writer.Send(new(PeerOp.Request, 0, 1, new byte[18], shared), new CancellationToken(true));
        var first = writer.Send(new(PeerOp.Request, 0, 2, new byte[18], shared));
        var second = writer.Send(new(PeerOp.Request, 0, 3, new byte[18], shared));
        shared.Dispose();
        var pump = writer.RunAsync(guard.Token);
        await ExpectAsync<OperationCanceledException>(() => withdrawn.WaitAsync(guard.Token), _ => true);
        var read = await pipe.Reader.ReadAsync(guard.Token);
        Check(pool.Returns == 0 && read.Buffer.Length == 2 * 634 && writer.ResidentBytes == 2 * 634,
            "A withdrawn attempt released bytes owned by another physical write.");
        pipe.Reader.AdvanceTo(read.Buffer.Start);
        await pipe.Reader.CompleteAsync();
        foreach (var sent in new[] { first, second })
            await ExpectAsync<RpcDeliveryException>(() => sent.WaitAsync(guard.Token), e => e.OutcomeUnknown);
        await ExpectAsync<System.IO.EndOfStreamException>(() => pump.WaitAsync(guard.Token), _ => true);
        Check(pool.Returns == 1 && writer.ResidentBytes == 0, "Shared payload was not released exactly once.");
        await pipe.Writer.CompleteAsync();
    }
}
