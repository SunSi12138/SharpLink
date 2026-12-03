using Microsoft.Extensions.Logging;
using SharpLink.Abstractions;
using SharpLink.Server;
using SharpLink.UnitTests.Runtime;
using System.IO.Pipelines;
using System.Linq;

namespace SharpLink.UnitTests.Server;

public partial class SharpLinkServerInvocationTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DetachedPayloadKeepsScopeAndPhysicalCallUntilSuccessOrFailure(bool fail)
    {
        var source = new PayloadCompletionSource();
        var output = new Pipe();
        using var logger = new SharpLinkServerRequestScopeReviewTests.ScopeCaptureLoggerFactory();
        await using var harness = new ServerDispatchHarness(
            new SynchronouslyRespondingStub(() => source.Task), output.Writer, 1024, loggerFactory: logger);
        const long requestId = 741;
        var launch = harness.LaunchDetached(requestId, ProtocolV2FrameFlags.HasReturn);
        Ensure(launch.IsCompletedSuccessfully, "detached launch must not wait for pending executor");
        Ensure(source.Consumptions == 0 && harness.GlobalActiveCalls == 1 &&
               harness.Connection.ActiveCalls == 1, "original physical call remains active");
        var snapshot = logger.Snapshot();
        Ensure(snapshot.BeginCount == 1 && snapshot.DisposeCount == 0,
            "request scope transferred, not prematurely disposed");
        logger.CreateLogger("caller").LogWarning("caller after launch");
        Ensure(!logger.Logs.Single(log => log.Message == "caller after launch").Scopes.Any(),
            "read-loop caller must not inherit request scope");

        if (fail)
            source.Fail(new InvalidOperationException("detached handler failure"));
        else
            source.Complete();
        Ensure(SpinWait.SpinUntil(() => logger.Snapshot().DisposeCount == 1, TimeSpan.FromSeconds(5)),
            "detached request scope must complete after the original result");
        Ensure(source.Consumptions == 1 && harness.GlobalActiveCalls == 0 &&
               harness.Connection.ActiveCalls == 0 &&
               !harness.Connection.CallCancellations.TryGetValue(requestId, out _),
            "result consumed once and call resources returned before scope disposal");
        await harness.Session.FlushSendQueueAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        var read = await output.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        EnsureResponseFrame(read.Buffer, harness.Session.RuntimeContext.Protocol, requestId,
            fail ? SharpLinkErrorCode.Internal : null,
            fail ? null : SynchronouslyRespondingStub.ResponseByte);
        output.Reader.AdvanceTo(read.Buffer.End);
        await output.Reader.CompleteAsync();
    }

    [Test]
    public async Task DetachedPayloadDeadlineRetainsOwnersAndDoesNotEmitLateResponse()
    {
        var source = new PayloadCompletionSource();
        var output = new Pipe();
        var clock = new ManualTimeProvider();
        using var logger = new SharpLinkServerRequestScopeReviewTests.ScopeCaptureLoggerFactory();
        var calls = 0;
        await using var harness = new ServerDispatchHarness(
            new SynchronouslyRespondingStub(() => ++calls == 1 ? source.Task : ValueTask.CompletedTask),
            output.Writer, 1024, clock, logger);
        var budget = TimeSpan.FromSeconds(1);
        var launch = harness.LaunchDetached(742,
            ProtocolV2FrameFlags.HasReturn | ProtocolV2FrameFlags.HasTimeBudget, budget);
        Ensure(launch.IsCompletedSuccessfully, "pending response is detached");
        clock.Advance(budget);
        Ensure(harness.Connection.CallCancellations.TryGetValue(742, out var state) &&
               state.Reason == ServerCallCancellationReason.DeadlineExceeded,
            "deadline still arbitrated by the original call state");
        Ensure(harness.GlobalActiveCalls == 1 && logger.Snapshot().DisposeCount == 0,
            "deadline does not release physical invocation or request scope");
        source.Complete();
        Ensure(SpinWait.SpinUntil(() => logger.Snapshot().DisposeCount == 1, TimeSpan.FromSeconds(5)),
            "physical completion releases the detached scope");
        Ensure(source.Consumptions == 1 && harness.GlobalActiveCalls == 0 &&
               harness.Connection.ActiveCalls == 0 &&
               !harness.Connection.CallCancellations.TryGetValue(742, out _),
            "original terminal owner and permit released once");
        await harness.Dispatch(743, ProtocolV2FrameFlags.HasReturn);
        await harness.Session.FlushSendQueueAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        var read = await output.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        var limits = harness.Session.RuntimeContext.Protocol;
        EnsureResponseFrame(read.Buffer, limits, 743, null, SynchronouslyRespondingStub.ResponseByte);
        var remaining = read.Buffer;
        while (ProtocolV2FrameParser.TryReadFrame(ref remaining, limits, out var header, out _))
            Ensure(header.RequestId != 742, "no late response from expired detached call");
        output.Reader.AdvanceTo(read.Buffer.End);
        await output.Reader.CompleteAsync();
    }

    [Test]
    public async Task DetachedPayloadBackpressureKeepsOriginalPermitAndScope()
    {
        var source = new PayloadCompletionSource();
        var output = new BlockingFlushPipeWriter();
        using var logger = new SharpLinkServerRequestScopeReviewTests.ScopeCaptureLoggerFactory();
        await using var harness = new ServerDispatchHarness(
            new SynchronouslyRespondingStub(() => source.Task), output, 1, loggerFactory: logger);
        harness.Session.SendHealthCheck(99);
        await output.FlushStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var launch = harness.LaunchDetached(744, ProtocolV2FrameFlags.HasReturn);
        Ensure(launch.IsCompletedSuccessfully, "pending launch returns immediately");
        source.Fail(new InvalidOperationException("detached failure under backpressure"));
        Ensure(SpinWait.SpinUntil(() => harness.Connection.CallCancellations.TryGetValue(744, out var state) &&
            state.Reason == ServerCallCancellationReason.Completed, TimeSpan.FromSeconds(5)),
            "response claimed before backpressured send completes");
        Ensure(harness.GlobalActiveCalls == 1 && harness.Connection.ActiveCalls == 1 &&
               logger.Snapshot().DisposeCount == 0, "permit and scope retained during backpressure");
        output.ReleaseFlush();
        Ensure(SpinWait.SpinUntil(() => logger.Snapshot().DisposeCount == 1, TimeSpan.FromSeconds(5)),
            "scope returned after backpressure releases");
        Ensure(source.Consumptions == 1 && harness.GlobalActiveCalls == 0 && harness.Connection.ActiveCalls == 0,
            "original response releases once");
        await harness.Session.FlushSendQueueAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        EnsureResponseFrame(output.WrittenMemory, harness.Session.RuntimeContext.Protocol, 744,
            SharpLinkErrorCode.Internal, null);
    }
}
