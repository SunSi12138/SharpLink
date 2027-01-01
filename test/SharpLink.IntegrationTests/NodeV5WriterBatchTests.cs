using System.IO.Pipelines;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ItemWindowWaitsForProducerAndEveryAcceptedFlush(bool timeout)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = guard.Token;
        var clock = new ManualTimeProvider();
        var limits = new NodeLimits { SendTimeout = TimeSpan.FromSeconds(2) };
        var pipe = new Pipe(new PipeOptions(pauseWriterThreshold: 1, resumeWriterThreshold: 1));
        var writer = new PeerWriter(pipe.Writer, limits, 1024, clock);
        var window = new PeerWriter.ItemWindow();
        var item = new PeerFrame(PeerOp.Item, 0, 1, [0, 0, 42]);
        writer.SendItem(item, window);
        var pump = writer.RunAsync(ct);
        var first = await pipe.Reader.ReadAsync(ct);
        pipe.Reader.AdvanceTo(first.Buffer.End);
        // A following flush is a fence for completion of the first write.
        var fence = writer.Send(new(PeerOp.Pong, 0, 2, []));
        var pong = await pipe.Reader.ReadAsync(ct);
        pipe.Reader.AdvanceTo(pong.Buffer.End);
        await fence.WaitAsync(ct);
        Check(!window.Task.IsCompleted, "The writer completed a live producer's window.");
        writer.SendItem(item, window);
        var second = await pipe.Reader.ReadAsync(ct);
        writer.SendItem(item, window);
        var done = window.Finish();
        Check(!done.IsCompleted && writer.ResidentBytes == 2 * item.Size,
            "The producer returned before its final flush.");
        if (timeout)
        {
            while (!clock.HasActiveTimerAt(limits.SendTimeout.Ticks)) await Task.Delay(1, ct);
            clock.Advance(limits.SendTimeout);
            await ExpectAsync<RpcDeliveryException>(() => done.WaitAsync(ct), error => error.OutcomeUnknown);
            await ExpectAsync<OperationCanceledException>(() => pump, _ => !guard.IsCancellationRequested);
            pipe.Reader.AdvanceTo(second.Buffer.End);
        }
        else
        {
            pipe.Reader.AdvanceTo(second.Buffer.End);
            var third = await pipe.Reader.ReadAsync(ct);
            Check(!done.IsCompleted, "The last blocked item lost its completion hold.");
            pipe.Reader.AdvanceTo(third.Buffer.End);
            await done.WaitAsync(ct);
            await guard.CancelAsync();
            await ExpectAsync<OperationCanceledException>(() => pump, _ => true);
        }
        Check(writer.ResidentBytes == 0, "The completed window retained its byte budget.");
        await pipe.Writer.CompleteAsync();
        await pipe.Reader.CompleteAsync();
    }

    [Test]
    public async Task WriterKeepsTheWholeBatchChargedAndDistinguishesUnsubmittedWorkOnTimeout()
    {
        var clock = new ManualTimeProvider();
        var limits = new NodeLimits
        {
            SendTimeout = TimeSpan.FromSeconds(2),
            SendBytes = 17 * 32 + 128,
            ResponseReserve = 64,
            ControlReserve = 64
        };
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var pipe = new Pipe(new PipeOptions(pauseWriterThreshold: 1, resumeWriterThreshold: 1));
        var writer = new PeerWriter(pipe.Writer, limits, 1024, clock);
        var sends = Enumerable.Range(1, 17).Select(id =>
            writer.Send(new(PeerOp.Request, 0, id, new byte[16]))).ToArray();
        var pump = writer.RunAsync(guard.Token);
        var read = await pipe.Reader.ReadAsync(guard.Token);
        Check(read.Buffer.Length == 16 * 32, "Expected sixteen ready frames in the first flush.");
        Check(sends.All(task => !task.IsCompleted) && writer.ResidentBytes == 17 * 32,
            "A blocked batch completed or returned its byte budget early.");
        await ExpectAsync<SharpLinkException>(() => writer.Send(new(PeerOp.Item, 0, 20, [0, 0])),
            error => error.Code == SharpLinkErrorCode.ResourceExhausted);

        clock.Advance(limits.SendTimeout);
        for (int i = 0; i < sends.Length; i++)
            await ExpectAsync<RpcDeliveryException>(() => sends[i].WaitAsync(guard.Token),
                error => error.OutcomeUnknown == (i < 16));
        await ExpectAsync<OperationCanceledException>(() => pump, _ => !guard.IsCancellationRequested);
        Check(writer.ResidentBytes == 0, "Batch failure leaked bytes.");
        pipe.Reader.AdvanceTo(read.Buffer.End);
        await pipe.Writer.CompleteAsync();
        await pipe.Reader.CompleteAsync();
    }

    [Test]
    public async Task WriterFlushesLargeFramesSeparatelyAndDoesNotWaitForMoreWork()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var pipe = new Pipe(new PipeOptions(pauseWriterThreshold: 1, resumeWriterThreshold: 1));
        var writer = new PeerWriter(pipe.Writer, new(), 8192);
        var first = writer.Send(new(PeerOp.Request, 0, 1, new byte[2032]));
        var second = writer.Send(new(PeerOp.Request, 0, 2, new byte[2032]));
        var third = writer.Send(new(PeerOp.Request, 0, 3, new byte[8192]));
        var last = writer.Send(new(PeerOp.Request, 0, 4, new byte[16]));
        var pump = writer.RunAsync(guard.Token);

        async Task Drain(int length, params Task[] pending)
        {
            var read = await pipe.Reader.ReadAsync(guard.Token);
            Check(read.Buffer.Length == length && pending.All(task => !task.IsCompleted),
                "Unexpected batch size or early receipt.");
            pipe.Reader.AdvanceTo(read.Buffer.End);
            await Task.WhenAll(pending).WaitAsync(guard.Token);
        }

        await Drain(4096, first, second);
        await Drain(8208, third);
        await Drain(32, last);
        var afterIdle = writer.Send(new(PeerOp.Request, 0, 5, new byte[16]));
        await Drain(32, afterIdle);
        Check(writer.ResidentBytes == 0, "Batch success leaked bytes.");
        await guard.CancelAsync();
        await ExpectAsync<OperationCanceledException>(() => pump, _ => true);
        await pipe.Reader.CompleteAsync();
        await pipe.Writer.CompleteAsync();
    }

    private sealed class SubmitFrame(Func<bool> submit) : IRequestSubmission
    {
        internal readonly TaskCompletionSource<Exception> Failure = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool TrySubmit() => submit();
        public void WriteFailed(Exception error) => Failure.SetResult(error);
    }

    [Test]
    public async Task WriterRechecksEachBatchedRequestBeforeSubmission()
    {
        var clock = new ManualTimeProvider();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var pipe = new Pipe();
        var writer = new PeerWriter(pipe.Writer, new(), 1024, clock);
        var shortBudget = RpcDeadline.Create(TimeSpan.FromSeconds(1), clock);
        var longBudget = RpcDeadline.Create(TimeSpan.FromSeconds(3), clock);
        var first = writer.Send(new(PeerOp.Request, 0, 1, new byte[18]), deadline: longBudget,
            submission: new SubmitFrame(() => { clock.Advance(TimeSpan.FromSeconds(1)); return true; }));
        var stale = new SubmitFrame(() => true);
        var rejected = new SubmitFrame(() => false);
        var expired = writer.Send(new(PeerOp.Request, 0, 2, new byte[18]), deadline: shortBudget, submission: stale);
        var withdrawn = writer.Send(new(PeerOp.Request, 0, 3, new byte[18]), submission: rejected);
        var last = writer.Send(new(PeerOp.Request, 0, 4, new byte[18]), deadline: longBudget);
        var pump = writer.RunAsync(guard.Token);
        await Task.WhenAll(first, last).WaitAsync(guard.Token);
        await ExpectAsync<SharpLinkException>(() => expired, error => error.Code == SharpLinkErrorCode.DeadlineExceeded);
        await ExpectAsync<RpcDeliveryException>(() => withdrawn, error => !error.OutcomeUnknown);
        Check(await stale.Failure.Task.WaitAsync(guard.Token) is SharpLinkException { Code: SharpLinkErrorCode.DeadlineExceeded } &&
            await rejected.Failure.Task.WaitAsync(guard.Token) is RpcDeliveryException { OutcomeUnknown: false },
            "A failed submission did not signal the pending reply.");
        foreach (var (id, seconds) in new[] { (1, 3), (4, 2) })
        {
            var frame = await PeerFrame.ReadAsync(pipe.Reader, 1024, guard.Token);
            Check(frame.Id == id && BinaryPrimitives.ReadInt64LittleEndian(frame.Body.AsSpan(8)) ==
                TimeSpan.FromSeconds(seconds).Ticks, "A rejected request escaped or a deadline was not refreshed.");
        }
        Check(writer.ResidentBytes == 0, "Rejected frames retained their byte reservation.");
        await guard.CancelAsync();
        await ExpectAsync<OperationCanceledException>(() => pump, _ => true);
        await pipe.Reader.CompleteAsync();
        await pipe.Writer.CompleteAsync();
    }
}
