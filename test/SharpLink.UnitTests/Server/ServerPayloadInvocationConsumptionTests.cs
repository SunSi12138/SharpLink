using SharpLink.Server;
using SharpLink.UnitTests.Runtime;
using System.IO.Pipelines;
using System.Threading.Tasks.Sources;

namespace SharpLink.UnitTests.Server;

public partial class SharpLinkServerInvocationTests
{
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task PayloadDispatchConsumesSourceBackedExecutorExactlyOnce(bool completedBeforeDispatchCheck)
    {
        var source = new PayloadCompletionSource();
        var output = new Pipe();
        await using var harness = new ServerDispatchHarness(
            new SynchronouslyRespondingStub(() =>
            {
                var completion = source.Task;
                if (completedBeforeDispatchCheck)
                    source.Complete();
                return completion;
            }), output.Writer, maxSendQueueBytes: 1024);

        var dispatch = harness.Dispatch(7, ProtocolV2FrameFlags.HasReturn);
        if (!completedBeforeDispatchCheck)
        {
            Ensure(!dispatch.IsCompleted && source.Consumptions == 0,
                "the pending executor stays owned by the dispatch awaiter");
            source.Complete();
        }
        await dispatch.AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        Ensure(source.Consumptions == 1 && harness.GlobalActiveCalls == 0 && harness.Connection.ActiveCalls == 0,
            "both completion schedules must consume once and release both call counters");

        await harness.Session.FlushSendQueueAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        var read = await output.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        EnsureResponseFrame(read.Buffer, harness.Session.RuntimeContext.Protocol, 7, null,
            SynchronouslyRespondingStub.ResponseByte);
        output.Reader.AdvanceTo(read.Buffer.End);
        await output.Reader.CompleteAsync();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task DispatchOwnerConsumesSourceExactlyOnce(bool completedBeforeOwnerCheck)
    {
        var source = new PayloadCompletionSource();
        var dispatch = source.Task;
        if (completedBeforeOwnerCheck)
            source.Complete();
        var consumed = SharpLinkServer.TryConsumeCompletedDispatch(dispatch);
        Ensure(consumed == completedBeforeOwnerCheck && source.Consumptions == (consumed ? 1 : 0),
            "an already-completed source must be consumed; a pending source belongs to the awaiter");
        if (!consumed)
        {
            source.Complete();
            await dispatch;
        }
        Ensure(source.Consumptions == 1, "the dispatch owner must return the frame exactly once");
    }

    [Test]
    public async Task PendingPayloadFailureRetainsCapacityThroughErrorSend()
    {
        var source = new PayloadCompletionSource();
        var output = new BlockingFlushPipeWriter();
        await using var harness = new ServerDispatchHarness(
            new SynchronouslyRespondingStub(() => source.Task), output, maxSendQueueBytes: 1);
        harness.Session.SendHealthCheck(99);
        await output.FlushStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        var dispatch = harness.Dispatch(7, ProtocolV2FrameFlags.HasReturn);
        Ensure(!dispatch.IsCompleted, "the payload executor must really suspend");
        source.Fail(new InvalidOperationException("delayed service failure"));
        Ensure(SpinWait.SpinUntil(() =>
                harness.Connection.CallCancellations.TryGetValue(7, out var state) &&
                state.Reason == ServerCallCancellationReason.Completed, TimeSpan.FromSeconds(2)),
            "the handler failure must claim a response before the blocked send can finish");
        Ensure(!dispatch.IsCompleted && harness.GlobalActiveCalls == 1 && harness.Connection.ActiveCalls == 1,
            "the physical dispatch must retain capacity while its error response is backpressured");

        output.ReleaseFlush();
        await dispatch.AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        Ensure(source.Consumptions == 1 && harness.GlobalActiveCalls == 0 && harness.Connection.ActiveCalls == 0,
            "the failure must consume the executor and release both counters exactly once");
        await harness.Session.FlushSendQueueAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        EnsureResponseFrame(output.WrittenMemory, harness.Session.RuntimeContext.Protocol, 7,
            SharpLinkErrorCode.Internal, null);
    }

    [Test]
    public async Task PendingPayloadDeadlineRetainsCapacityUntilPhysicalCompletion()
    {
        var source = new PayloadCompletionSource();
        var output = new Pipe();
        var clock = new ManualTimeProvider();
        var invocations = 0;
        await using var harness = new ServerDispatchHarness(
            new SynchronouslyRespondingStub(() => ++invocations == 1 ? source.Task : ValueTask.CompletedTask),
            output.Writer, maxSendQueueBytes: 1024, timeProvider: clock);
        var budget = TimeSpan.FromSeconds(1);
        var dispatch = harness.Dispatch(7, ProtocolV2FrameFlags.HasReturn | ProtocolV2FrameFlags.HasTimeBudget, budget);
        clock.Advance(budget);
        Ensure(harness.Connection.CallCancellations.TryGetValue(7, out var state) &&
               state.Reason == ServerCallCancellationReason.DeadlineExceeded,
            "the actual connection scheduler must expire the suspended payload call");
        Ensure(!dispatch.IsCompleted && harness.GlobalActiveCalls == 1 && harness.Connection.ActiveCalls == 1,
            "deadline expiry alone must not release a handler that has not returned");

        source.Complete();
        await dispatch.AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        Ensure(source.Consumptions == 1 && harness.GlobalActiveCalls == 0 && harness.Connection.ActiveCalls == 0 &&
               !harness.Connection.CallCancellations.TryGetValue(7, out _),
            "physical completion must release the tracked call before capacity is reused");
        await harness.Dispatch(8, ProtocolV2FrameFlags.HasReturn);
        await harness.Session.FlushSendQueueAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        var read = await output.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        var limits = harness.Session.RuntimeContext.Protocol;
        EnsureResponseFrame(read.Buffer, limits, 8, null, SynchronouslyRespondingStub.ResponseByte);
        var remaining = read.Buffer;
        while (ProtocolV2FrameParser.TryReadFrame(ref remaining, limits, out var header, out _))
            Ensure(header.RequestId != 7, "an expired payload call must not emit a late response");
        output.Reader.AdvanceTo(read.Buffer.End);
        await output.Reader.CompleteAsync();
    }

    private sealed class PayloadCompletionSource : IValueTaskSource
    {
        private ManualResetValueTaskSourceCore<bool> _core = new() { RunContinuationsAsynchronously = true };
        public int Consumptions { get; private set; }
        public ValueTask Task => new(this, _core.Version);
        public void Complete() => _core.SetResult(true);
        public void Fail(Exception error) => _core.SetException(error);

        public void GetResult(short token)
        {
            Consumptions++;
            _core.GetResult(token);
        }

        public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token,
            ValueTaskSourceOnCompletedFlags flags) => _core.OnCompleted(continuation, state, token, flags);
    }
}
