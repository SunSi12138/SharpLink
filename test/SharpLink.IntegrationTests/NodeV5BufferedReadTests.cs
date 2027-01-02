using System.IO.Pipelines;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    public async Task BufferedBusinessFramesStopAtControlAndKeepIndependentBytes()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var bytes = new ArrayBufferWriter<byte>();
        new PeerFrame(PeerOp.Request, 1, 1, I64(42)).Write(bytes);
        new PeerFrame(PeerOp.Response, 0, 2, I64(43)).Write(bytes);
        new PeerFrame(PeerOp.GoAway, 0, 0, I64(2)).Write(bytes);
        new PeerFrame(PeerOp.Request, 1, 3, I64(44)).Write(bytes);
        using var stream = new MemoryStream(bytes.WrittenSpan.ToArray());
        var reader = new ReadOwnershipPipeReader(PipeReader.Create(stream));
        var prefix = new List<PeerFrame>();
        var control = await PeerFrame.ReadAsync(reader, 8, guard.Token, submitPrefix: prefix.Add);
        Check(prefix.Count == 2 && prefix[0].Id == 1 && prefix[1].Id == 2 && control.Kind == PeerOp.GoAway,
            "The reader must submit each complete prefix frame in order and stop at GoAway.");
        var next = await PeerFrame.ReadAsync(reader, 8, guard.Token, submitPrefix: prefix.Add);
        await ExpectAsync<EndOfStreamException>(() =>
            PeerFrame.ReadAsync(reader, 8, guard.Token, submitPrefix: prefix.Add).AsTask(), _ => true);
        await reader.CompleteAsync().AsTask().WaitAsync(guard.Token);
        Check(prefix.Count == 2 && next.Id == 3 && prefix[0].Body.SequenceEqual(I64(42)) &&
            prefix[1].Body.SequenceEqual(I64(43)), "A buffered frame was replayed or lost its independent body.");
    }

    [Test]
    [Arguments(1)]
    [Arguments(15)]
    [Arguments(16)]
    [Arguments(23)]
    public async Task BufferedReadDispatchesCompleteRequestBeforeWaitingForPartialFrame(int split)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var bytes = new ArrayBufferWriter<byte>();
        new PeerFrame(PeerOp.Request, 1, 1, I64(42)).Write(bytes);
        new PeerFrame(PeerOp.Response, 0, 2, I64(43)).Write(bytes);
        var pipe = new Pipe(new PipeOptions(pauseWriterThreshold: 24, resumeWriterThreshold: 16));
        var writing = pipe.Writer.WriteAsync(bytes.WrittenMemory[..(24 + split)], guard.Token);
        var prefix = new List<PeerFrame>();
        var pending = PeerFrame.ReadAsync(pipe.Reader, 8, guard.Token, submitPrefix: prefix.Add);
        if (split < 16)
        {
            prefix.Add(await pending);
            pending = PeerFrame.ReadAsync(pipe.Reader, 8, guard.Token, submitPrefix: prefix.Add);
        }
        await writing;
        Check(!pending.IsCompleted && prefix.Count == 1 && prefix[0].Id == 1,
            "A partial successor must release pipe pressure without delaying an earlier request.");
        await pipe.Writer.CompleteAsync();
        await ExpectAsync<EndOfStreamException>(() => pending.AsTask(), _ => true);
        await pipe.Reader.CompleteAsync();
    }

    [Test]
    public async Task BufferedPrefixBeforeTruncatedLargeResponseReturnsLease()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var bytes = new ArrayBufferWriter<byte>();
        new PeerFrame(PeerOp.Request, 1, 1, I64(42)).Write(bytes);
        new PeerFrame(PeerOp.Response, 0, 2, new byte[PeerPayload.Threshold]).Write(bytes);
        using var stream = new MemoryStream(bytes.WrittenSpan[..64].ToArray());
        var reader = new ReadOwnershipPipeReader(PipeReader.Create(stream));
        var pool = new CountingPayloadPool();
        var prefix = new List<PeerFrame>();
        await ExpectAsync<EndOfStreamException>(() =>
            PeerFrame.ReadAsync(reader, PeerPayload.Threshold, guard.Token, pool, prefix.Add).AsTask(), _ => true);
        await reader.CompleteAsync().AsTask().WaitAsync(guard.Token);
        Check(prefix.Count == 1 && prefix[0].Id == 1 && pool.Returns == 1,
            "The reader must dispatch only the request and release the truncated response exactly once.");
    }

    [Test]
    [Arguments("cancel")]
    [Arguments("close")]
    [Arguments("pending")]
    [Arguments("fault")]
    [Arguments("invalid")]
    public async Task BufferedReadReleasesOwnershipOnInterruptedPrefix(string reason)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(guard.Token);
        var bytes = new ArrayBufferWriter<byte>();
        for (int i = 1; i <= 3; i++) new PeerFrame(PeerOp.Request, 1, i, I64(i)).Write(bytes);
        byte[] wire = bytes.WrittenSpan.ToArray();
        if (reason == "invalid") wire[24] = 0;
        using var stream = new MemoryStream(wire);
        var reader = new ReadOwnershipPipeReader(PipeReader.Create(stream));
        var count = 0;
        void Submit(PeerFrame frame)
        {
            ++count;
            if (reason == "cancel") stop.Cancel();
            if (reason == "close") reader.Complete();
            if (reason == "pending") reader.CancelPendingRead();
            if (reason == "fault") throw new IOException("dispatch failed");
        }
        var read = PeerFrame.ReadAsync(reader, 8, stop.Token, submitPrefix: Submit).AsTask();
        await ExpectAsync<Exception>(() => read, e => reason switch
        {
            "cancel" => e is OperationCanceledException && !guard.IsCancellationRequested,
            "close" or "pending" => e is EndOfStreamException,
            "fault" => e is IOException { Message: "dispatch failed" },
            _ => e is SharpLinkException { Code: SharpLinkErrorCode.ProtocolViolation }
        });
        await reader.CompleteAsync().AsTask().WaitAsync(guard.Token);
        Check(count == 1, "A stopped prefix dispatched a later request.");
    }
}
