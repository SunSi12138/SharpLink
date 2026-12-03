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
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(true, true)]
    public async Task DetachedPayloadKeepsScopeAndPhysicalCallUntilSuccessOrFailure(bool fail, bool ready)
    {
        var source = new PayloadCompletionSource();
        var output = new Pipe();
        using var logger = new SharpLinkServerRequestScopeReviewTests.ScopeCaptureLoggerFactory();
        await using var harness = new ServerDispatchHarness(
            new SynchronouslyRespondingStub(() => source.Task, canOmitCallContext: ready), output.Writer, 1024, loggerFactory: logger);
        const long requestId = 741;
        var launch = harness.LaunchDetached(requestId, ProtocolV2FrameFlags.HasReturn);
        Ensure(launch.IsCompletedSuccessfully, "detached launch must not wait for pending executor");
        Ensure(source.Consumptions == 0 && harness.GlobalActiveCalls == 1 &&
               harness.Connection.ActiveCalls == 1 && harness.Connection.NStudyBindings.Snapshot().Users == 1,
            "original physical call and exact binding remain active");
        Ensure(harness.Connection.CallCancellations.TryGetValue(requestId, out var pendingState) &&
               pendingState.HasReadyInvocationForDiagnostics == ready, "exact prepared handler path selected");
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
               !harness.Connection.CallCancellations.TryGetValue(requestId, out _) &&
               harness.Connection.NStudyBindings.Snapshot().Users == 0,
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
    [Arguments(false)]
    [Arguments(true)]
    public async Task DetachedPayloadDeadlineRetainsOwnersAndDoesNotEmitLateResponse(bool ready)
    {
        var source = new PayloadCompletionSource();
        var output = new Pipe();
        var clock = new ManualTimeProvider();
        using var logger = new SharpLinkServerRequestScopeReviewTests.ScopeCaptureLoggerFactory();
        var calls = 0;
        await using var harness = new ServerDispatchHarness(
            new SynchronouslyRespondingStub(() => ++calls == 1 ? source.Task : ValueTask.CompletedTask,
                canOmitCallContext: ready),
            output.Writer, 1024, clock, logger);
        var budget = TimeSpan.FromSeconds(1);
        var launch = harness.LaunchDetached(742,
            ProtocolV2FrameFlags.HasReturn | ProtocolV2FrameFlags.HasTimeBudget, budget);
        Ensure(launch.IsCompletedSuccessfully, "pending response is detached");
        clock.Advance(budget);
        Ensure(harness.Connection.CallCancellations.TryGetValue(742, out var state) &&
               state.Reason == ServerCallCancellationReason.DeadlineExceeded &&
               state.HasReadyInvocationForDiagnostics == ready,
            "deadline still arbitrated by the original call state on the intended path");
        Ensure(harness.GlobalActiveCalls == 1 && logger.Snapshot().DisposeCount == 0 &&
               harness.Connection.NStudyBindings.Snapshot().Users == 1,
            "deadline does not release physical invocation or request scope");
        source.Complete();
        Ensure(SpinWait.SpinUntil(() => logger.Snapshot().DisposeCount == 1, TimeSpan.FromSeconds(5)),
            "physical completion releases the detached scope");
        Ensure(source.Consumptions == 1 && harness.GlobalActiveCalls == 0 &&
               harness.Connection.ActiveCalls == 0 &&
               !harness.Connection.CallCancellations.TryGetValue(742, out _) &&
               harness.Connection.NStudyBindings.Snapshot().Users == 0,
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
    [Arguments(false, true)]
    [Arguments(true, true)]
    [Arguments(true, false)]
    public async Task DetachedPayloadBackpressureKeepsOriginalPermitAndScope(bool ready, bool fail)
    {
        var source = new PayloadCompletionSource();
        var output = new BlockingFlushPipeWriter();
        using var logger = new SharpLinkServerRequestScopeReviewTests.ScopeCaptureLoggerFactory();
        await using var harness = new ServerDispatchHarness(
            new SynchronouslyRespondingStub(() => source.Task, canOmitCallContext: ready), output, 1, loggerFactory: logger);
        harness.Session.SendHealthCheck(99);
        await output.FlushStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var launch = harness.LaunchDetached(744, ProtocolV2FrameFlags.HasReturn);
        Ensure(launch.IsCompletedSuccessfully, "pending launch returns immediately");
        Ensure(harness.Connection.CallCancellations.TryGetValue(744, out var pendingState) &&
               pendingState.HasReadyInvocationForDiagnostics == ready, "exact pending owner selected");
        if (fail)
            source.Fail(new InvalidOperationException("detached failure under backpressure"));
        else
            source.Complete();
        Ensure(SpinWait.SpinUntil(() => harness.Connection.CallCancellations.TryGetValue(744, out var state) &&
            state.Reason == ServerCallCancellationReason.Completed, TimeSpan.FromSeconds(5)),
            "response claimed before backpressured send completes");
        Ensure(harness.GlobalActiveCalls == 1 && harness.Connection.ActiveCalls == 1 &&
               logger.Snapshot().DisposeCount == 0 && harness.Connection.NStudyBindings.Snapshot().Users == 1,
            "permit, binding and scope retained during backpressure");
        output.ReleaseFlush();
        Ensure(SpinWait.SpinUntil(() => logger.Snapshot().DisposeCount == 1, TimeSpan.FromSeconds(5)),
            "scope returned after backpressure releases");
        Ensure(source.Consumptions == 1 && harness.GlobalActiveCalls == 0 && harness.Connection.ActiveCalls == 0 &&
               harness.Connection.NStudyBindings.Snapshot().Users == 0, "original response and binding release once");
        await harness.Session.FlushSendQueueAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        EnsureResponseFrame(output.WrittenMemory, harness.Session.RuntimeContext.Protocol, 744,
            fail ? SharpLinkErrorCode.Internal : null,
            fail ? null : SynchronouslyRespondingStub.ResponseByte);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task FusedOwnerCannotReturnUntilBothPhysicalCleanupAndConsumption(bool cleanupFirst)
    {
        var output = new Pipe();
        await using var harness = new ServerDispatchHarness(new SynchronouslyRespondingStub(), output.Writer, 1024);
        var state = ServerCallCancellationState.Rent(745, default, TimeProvider.System,
            CancellationToken.None, CancellationToken.None, supportsCooperativeCancellation: false);
        var lease = state.CaptureLease(745);
        state.ArmDetachedResponse();
        var source = new PayloadCompletionSource();
        var scope = new CompletionScope();
        IDisposable? scopeUse = scope;
        NStudyServerBindings.Use binding = default;
        var otherRentals = new List<ServerCallCancellationState>();
        var leaseHeld = false;
        var registered = false;
        try
        {
            if (!cleanupFirst)
            {
                leaseHeld = lease.TryAcquire();
                Ensure(leaseHeld, "an already captured external use owns the original generation");
                state.Dispose();
                // ReturnCore remains deferred by the original use.
                source.Complete();
            }
            else
            {
                // Inner physical cleanup can win before the outer consumer even registers.
                state.Dispose();
                Ensure(state.RequestId == 0, "the original cleanup already ran");
            }

            state.ObserveDetachedResponse(harness.Server, source.Task, ref binding, ref scopeUse);
            registered = true;
            Ensure(scopeUse is null, "scope ownership transferred before registering");
            if (!cleanupFirst)
            {
                await scope.Finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Ensure(source.Consumptions == 1 && state.RequestId == 745,
                    "consumption finished but physical generation is still leased");
            }

            for (var i = 0; i < 64; i++)
            {
                var other = ServerCallCancellationState.Rent(800 + i, default, TimeProvider.System,
                    CancellationToken.None, CancellationToken.None, supportsCooperativeCancellation: false);
                otherRentals.Add(other);
                Ensure(!ReferenceEquals(state, other), "state was reissued while one owner was still live");
            }
            if (cleanupFirst)
            {
                source.Complete();
                await scope.Finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
            else
            {
                // The original external user's exit is the other half of the join.
                leaseHeld = false;
                lease.ReleaseUse();
            }
            Ensure(source.Consumptions == 1, "original response consumed exactly once");
        }
        finally
        {
            if (registered && cleanupFirst && source.Consumptions == 0)
            {
                // The successful test has already published and consumed. On a failed
                // assertion, release the producer so it cannot strand the detached owner.
                try { source.Complete(); } catch (InvalidOperationException) { }
                await scope.Finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
            if (leaseHeld)
                lease.ReleaseUse();
            foreach (var other in otherRentals)
                other.Dispose();
            await output.Reader.CompleteAsync();
        }
    }

    private sealed class CompletionScope : IDisposable
    {
        internal TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Dispose() => Finished.TrySetResult();
    }
}
