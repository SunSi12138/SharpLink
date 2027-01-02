using System.IO.Pipelines;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    public async Task WriterShutdownAndFirstProducerCanBothSignalAnIdlePump()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var pipe = new Pipe();
        var writer = new PeerWriter(pipe.Writer, new(), 1024);
        var pending = writer.Send(new(PeerOp.Request, 0, 1, new byte[18]));
        var pump = writer.RunAsync(new CancellationToken(true));
        await ExpectAsync<OperationCanceledException>(() => pump.WaitAsync(guard.Token), _ => !guard.IsCancellationRequested);
        await ExpectAsync<RpcDeliveryException>(() => pending.WaitAsync(guard.Token), e => !e.OutcomeUnknown);
        Check(!pipe.Reader.TryRead(out _) && writer.ResidentBytes == 0,
            "A pre-cancelled pump submitted work or retained its reservation.");
        await pipe.Reader.CompleteAsync();
        await pipe.Writer.CompleteAsync();
    }

    [Test]
    public async Task WriterReusedEntriesKeepReceiptsAndSubmissionChecksIndependent()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var stop = new CancellationTokenSource();
        var pipe = new Pipe();
        var writer = new PeerWriter(pipe.Writer, new(), 1024);
        var pump = writer.RunAsync(stop.Token);
        var all = new HashSet<Task>(ReferenceEqualityComparer.Instance);
        for (int i = 1; i <= 96; ++i)
        {
            var submit = new SubmitFrame(() => i % 3 != 0);
            var receipt = writer.Send(new(PeerOp.Request, 0, i, new byte[18]), submission: submit);
            Check(all.Add(receipt), "A prior flush receipt was reused.");
            if (i % 3 == 0)
            {
                await ExpectAsync<RpcDeliveryException>(() => receipt.WaitAsync(guard.Token), e => !e.OutcomeUnknown);
                Check(await submit.Failure.Task.WaitAsync(guard.Token) is RpcDeliveryException { OutcomeUnknown: false },
                    "A rejected entry notified the wrong submission.");
            }
            else
            {
                await receipt.WaitAsync(guard.Token);
                var frame = await PeerFrame.ReadAsync(pipe.Reader, 1024, guard.Token);
                Check(frame.Id == i && !submit.Failure.Task.IsCompleted, "A reused entry carried a stale submission.");
            }
        }
        await stop.CancelAsync();
        await ExpectAsync<OperationCanceledException>(() => pump.WaitAsync(guard.Token), _ => !guard.IsCancellationRequested);
        Check(writer.ResidentBytes == 0, "A stopped pump retained a completed reservation.");
        await pipe.Reader.CompleteAsync();
        await pipe.Writer.CompleteAsync();
    }

    [Test]
    public async Task WriterWakesForConcurrentBurstsWithoutSubmittingOnTheSignallingStack()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var stop = new CancellationTokenSource();
        var pipe = new Pipe();
        var writer = new PeerWriter(pipe.Writer, new(), 1024);
        var pump = writer.RunAsync(stop.Token);
        const int producers = 4, burst = 12;
        for (int turn = 0; turn < 32; ++turn)
        {
            var offset = turn * producers * burst;
            await Task.WhenAll(Enumerable.Range(0, producers).Select(async worker =>
            {
                var posting = new object();
                var receipts = new Task[burst];
                await Task.Yield();
                lock (posting)
                {
                    for (int i = 0; i < burst; ++i)
                    {
                        var id = offset + worker * burst + i + 1;
                        // Only an inline pump can be running inside this producer's lock.
                        var submission = new SubmitFrame(() => !Monitor.IsEntered(posting));
                        receipts[i] = writer.Send(new(PeerOp.Request, 0, id, new byte[18]), submission: submission);
                    }
                }
                await Task.WhenAll(receipts).WaitAsync(guard.Token);
            }));
            var ids = new HashSet<long>();
            for (int i = 0; i < producers * burst; ++i)
            {
                var frame = await PeerFrame.ReadAsync(pipe.Reader, 1024, guard.Token);
                Check(frame.Id > offset && frame.Id <= offset + producers * burst && ids.Add(frame.Id),
                    "A pump wake repeated a frame or retained one across turns.");
            }
            Check(writer.ResidentBytes == 0, "A completed burst retained its byte reservation.");
        }
        await stop.CancelAsync();
        await ExpectAsync<OperationCanceledException>(() => pump.WaitAsync(guard.Token), _ => !guard.IsCancellationRequested);
        await pipe.Reader.CompleteAsync();
        await pipe.Writer.CompleteAsync();
    }
}
