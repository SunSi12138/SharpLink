using SharpLink.Server;
using SharpLink.UnitTests.Runtime;
using System.Diagnostics;
using System.IO.Pipelines;
using System.Threading.Tasks.Sources;

namespace SharpLink.UnitTests.Server;

public partial class SharpLinkServerInvocationTests
{
    [Test]
    [Arguments(true, true)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(false, false)]
    public async Task PayloadDispatchConsumesSourceBackedExecutorExactlyOnce(
        bool completedBeforeDispatchCheck, bool canOmitCallContext)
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
            }, canOmitCallContext), output.Writer, maxSendQueueBytes: 1024);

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

    [Test]
    public async Task SnapshotFreeUnaryDiscardsPartialOutputOnSynchronousThrow()
    {
        var output = new Pipe();
        var calls = 0;
        await using var harness = new ServerDispatchHarness(
            new SynchronouslyRespondingStub(() => ++calls == 1
                ? throw new SharpLinkException(SharpLinkErrorCode.Unavailable, "handler failed after writing")
                : ValueTask.CompletedTask, canOmitCallContext: true), output.Writer, maxSendQueueBytes: 1024);

        await harness.Dispatch(7, ProtocolV2FrameFlags.HasReturn);
        await harness.Dispatch(8, ProtocolV2FrameFlags.HasReturn);
        Ensure(calls == 2 && harness.GlobalActiveCalls == 0 && harness.Connection.ActiveCalls == 0,
            "the failed call must release its permits and leave the session usable");
        await harness.Session.FlushSendQueueAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        var read = await output.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        var limits = harness.Session.RuntimeContext.Protocol;
        EnsureResponseFrame(read.Buffer, limits, 7, SharpLinkErrorCode.Unavailable, null);
        EnsureResponseFrame(read.Buffer, limits, 8, null, SynchronouslyRespondingStub.ResponseByte);
        output.Reader.AdvanceTo(read.Buffer.End);
        await output.Reader.CompleteAsync();
    }

    [Test]
    [NotInParallel]
    [Arguments(true)]
    [Arguments(false)]
    public async Task SynchronousExecutorFaultWithActivityConsumesItsSourceOnce(bool canOmitCallContext)
    {
        var stopped = 0;
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => ReferenceEquals(source, SharpLinkTelemetry.ServerActivitySource),
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            SampleUsingParentId = static (ref ActivityCreationOptions<string> _) => ActivitySamplingResult.AllData,
            ActivityStopped = _ => Interlocked.Increment(ref stopped),
        };
        ActivitySource.AddActivityListener(listener);
        var source = new PayloadCompletionSource();
        source.Fail(new SharpLinkException(SharpLinkErrorCode.Unavailable, "synchronous failure"));
        var output = new Pipe();
        await using var harness = new ServerDispatchHarness(
            new SynchronouslyRespondingStub(() => source.Task, canOmitCallContext), output.Writer, maxSendQueueBytes: 1024);
        await harness.Dispatch(7, ProtocolV2FrameFlags.HasReturn).AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        Ensure(source.Consumptions == 1 && stopped == 1 && harness.GlobalActiveCalls == 0 &&
            harness.Connection.ActiveCalls == 0, "the source, telemetry and permits must settle once");
        await harness.Session.FlushSendQueueAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        var read = await output.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        EnsureResponseFrame(read.Buffer, harness.Session.RuntimeContext.Protocol, 7,
            SharpLinkErrorCode.Unavailable, null);
        output.Reader.AdvanceTo(read.Buffer.End);
        await output.Reader.CompleteAsync();
    }

    [Test]
    public async Task GeneratedInputCleanupConsumesSuccessAndOrdersBothFailures()
    {
        var output = new Pipe();
        await using var harness = new ServerDispatchHarness(
            new SynchronouslyRespondingStub(), output.Writer, maxSendQueueBytes: 1024);
        var calls = harness.Connection.CallCancellations;
        var bridge = new ServerGeneratedBridge(harness.Server, harness.Session, calls);
        var successful = new PayloadCompletionSource();
        successful.Complete();
        await SharpLinkServer.FinishGeneratedInputInvocationAsync(successful.Task, bridge, 7);
        Ensure(successful.Consumptions == 1, "a completed source must be consumed before returning");

        using var state = ServerCallCancellationState.Rent(8, default, TimeProvider.System,
            CancellationToken.None, CancellationToken.None, supportsCooperativeCancellation: true);
        state.SetEarlyInputStreamCount(1);
        var cleanup = new PendingInputClose();
        state.TrackGeneratedInput(cleanup);
        calls.Set(8, state);
        try
        {
            var invocation = new PayloadCompletionSource();
            var finish = SharpLinkServer.FinishGeneratedInputInvocationAsync(invocation.Task, bridge, 8);
            Ensure(!finish.IsCompleted && cleanup.Calls == 0, "cleanup must wait for the invocation");
            var handlerError = new InvalidOperationException("handler");
            var cleanupError = new InvalidOperationException("cleanup");
            invocation.Fail(handlerError);
            await cleanup.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Ensure(!finish.IsCompleted && invocation.Consumptions == 1, "the handler must settle before cleanup");
            cleanup.Release.SetException(cleanupError);
            Exception? failure = null;
            try { await finish.AsTask().WaitAsync(TimeSpan.FromSeconds(2)); }
            catch (Exception exception) { failure = exception; }
            Ensure(failure is AggregateException aggregate && aggregate.InnerExceptions.Count == 2 &&
                ReferenceEquals(aggregate.InnerExceptions[0], handlerError) &&
                ReferenceEquals(aggregate.InnerExceptions[1], cleanupError) && cleanup.Calls == 1,
                "handler and cleanup errors must be preserved in that order");
        }
        finally
        {
            cleanup.Release.TrySetResult();
            calls.TryRemove(8, state);
            await output.Reader.CompleteAsync();
        }
    }

    private sealed class PendingInputClose : ServerGeneratedInputOwner
    {
        internal readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Calls;

        internal override ValueTask CloseAsync()
        {
            Interlocked.Increment(ref Calls);
            Started.TrySetResult();
            return new(Release.Task);
        }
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
