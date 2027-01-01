using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.IO.Pipelines;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test, NotInParallel]
    public async Task SendDeadlineMeasuresBothQueuedAndDeferredFramesAfterReturningTheirReceipts()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var clock = new ManualTimeProvider();
        var limits = ReplyLimits();
        var pipe = new Pipe(new PipeOptions(pauseWriterThreshold: 1, resumeWriterThreshold: 1));
        var writer = new PeerWriter(pipe.Writer, limits, limits.MaxPayloadBytes, clock);
        var samples = new ConcurrentQueue<double>();
        var observing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        using var meter = new MeterListener
        {
            InstrumentPublished = static (instrument, listener) =>
            {
                if (instrument.Meter.Name == "SharpLink" && instrument.Name == "rpc.queue.duration")
                    listener.EnableMeasurementEvents(instrument);
            }
        };
        meter.SetMeasurementEventCallback<double>((_, seconds, tags, _) =>
        {
            samples.Enqueue(tags.Length == 1 && tags[0].Key == "rpc.stage" && tags[0].Value is "send"
                ? seconds : double.NaN);
            if (samples.Count != 2) return;
            observing.TrySetResult();
            resume.Wait(ct);
        });
        meter.Start();

        Task? pump = null;
        SequencePosition? held = null;
        Task submitted = Task.CompletedTask, queued = Task.CompletedTask, deferred = Task.CompletedTask;
        try
        {
            submitted = writer.Send(new(PeerOp.Response, 1, 1, new byte[8]));
            pump = writer.RunAsync(ct);
            held = (await pipe.Reader.ReadAsync(ct)).Buffer.End;
            // The second reply fits the lane. The third needs the whole 128-byte
            // response allowance and must remain a recipe until capacity returns.
            queued = writer.Send(new(PeerOp.Response, 1, 2, new byte[8]));
            var encoded = 0;
            deferred = writer.SendWhenReady(PeerOp.Response, 1, 3, 112, () =>
            {
                Interlocked.Increment(ref encoded);
                return new byte[112];
            });
            Check(samples.Count == 1 && writer.ResidentBytes == 48 && !queued.IsCompleted && !deferred.IsCompleted,
                "Only the selected frame should have a queue measurement.");
            while (!clock.HasActiveTimerAt(limits.SendTimeout.Ticks)) await Task.Delay(1, ct);
            clock.Advance(limits.SendTimeout);

            Check(await Task.WhenAny(observing.Task, pump).WaitAsync(ct) == observing.Task,
                "Writer shutdown lost queue measurements for unselected frames.");
            await ExpectAsync<RpcDeliveryException>(() => submitted.WaitAsync(ct), e => e.OutcomeUnknown);
            foreach (var pending in new[] { queued, deferred })
                await ExpectAsync<RpcDeliveryException>(() => pending.WaitAsync(ct), e => !e.OutcomeUnknown);
            Check(writer.ResidentBytes == 0 && !pump.IsCompleted && !ct.IsCancellationRequested,
                "A queue observer held the writer gate or delayed the refund.");
            resume.Set();
            await ExpectAsync<OperationCanceledException>(() => pump.WaitAsync(ct), _ => !ct.IsCancellationRequested);
            Check(encoded == 0 && samples.Count == 3 && samples.All(value => double.IsFinite(value) && value >= 0),
                $"Expected one send duration per accepted frame, got [{string.Join(", ", samples)}].");
        }
        finally
        {
            resume.Set();
            await DrainWriterAsync(writer, pipe, guard, pump, held, [submitted, queued, deferred]);
        }
    }
}
