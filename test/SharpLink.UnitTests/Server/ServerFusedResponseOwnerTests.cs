using Microsoft.Extensions.Logging;
using SharpLink.Abstractions;
using SharpLink.Server;
using SharpLink.UnitTests.Runtime;
using System.IO.Pipelines;
using System.Linq;
using System.Reflection;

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
               harness.Connection.ActiveCalls == 1 && harness.Connection.PreparedBindings.Snapshot().Users == 1,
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
               harness.Connection.PreparedBindings.Snapshot().Users == 0,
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
               harness.Connection.PreparedBindings.Snapshot().Users == 1,
            "deadline does not release physical invocation or request scope");
        source.Complete();
        Ensure(SpinWait.SpinUntil(() => logger.Snapshot().DisposeCount == 1, TimeSpan.FromSeconds(5)),
            "physical completion releases the detached scope");
        Ensure(source.Consumptions == 1 && harness.GlobalActiveCalls == 0 &&
               harness.Connection.ActiveCalls == 0 &&
               !harness.Connection.CallCancellations.TryGetValue(742, out _) &&
               harness.Connection.PreparedBindings.Snapshot().Users == 0,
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
               logger.Snapshot().DisposeCount == 0 && harness.Connection.PreparedBindings.Snapshot().Users == 1,
            "permit, binding and scope retained during backpressure");
        output.ReleaseFlush();
        Ensure(SpinWait.SpinUntil(() => logger.Snapshot().DisposeCount == 1, TimeSpan.FromSeconds(5)),
            "scope returned after backpressure releases");
        Ensure(source.Consumptions == 1 && harness.GlobalActiveCalls == 0 && harness.Connection.ActiveCalls == 0 &&
               harness.Connection.PreparedBindings.Snapshot().Users == 0, "original response and binding release once");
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
        ServerPreparedBindings.Use binding = default;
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

    [Test]
    [NotInParallel]
    [Arguments(false, false, false)]
    [Arguments(true, false, false)]
    [Arguments(false, true, false)]
    [Arguments(true, true, false)]
    [Arguments(false, false, true)]
    [Arguments(true, false, true)]
    [Arguments(false, true, true)]
    [Arguments(true, true, true)]
    public async Task DetachedShutdownJoinsInvocationSendAndExternalLease(bool ready, bool stopServer, bool sendPending)
    {
        const long requestId = 748;
        var source = new PayloadCompletionSource();
        var output = new BlockingFlushPipeWriter();
        using var logger = new SharpLinkServerRequestScopeReviewTests.ScopeCaptureLoggerFactory();
        await using var harness = new ServerDispatchHarness(
            new SynchronouslyRespondingStub(() => source.Task, canOmitCallContext: ready),
            output, 1, loggerFactory: logger);
        var limits = harness.Session.RuntimeContext.Protocol;
        if (stopServer)
            harness.RegisterConnectionForStop();
        // Occupy real send budget and park the transport flush before dispatch.
        harness.Session.SendHealthCheck(99);
        await output.FlushStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var launch = harness.LaunchDetached(requestId, ProtocolV2FrameFlags.HasReturn,
            serverLoopToken: harness.Connection.ConnectionToken);
        Ensure(launch.IsCompletedSuccessfully, "request detached with original loop token");
        Ensure(harness.Connection.CallCancellations.TryGetValue(requestId, out var state) &&
            state.HasReadyInvocationForDiagnostics == ready,
            "actual ready/fallback route selected");
        var lease = state!.CaptureLease(requestId);
        Ensure(lease.TryAcquire(), "hold the exact original external generation");
        var published = false;
        Task? shutdown = null;
        var otherRentals = new List<ServerCallCancellationState>();
        try
        {
            if (sendPending)
            {
                source.Complete();
                published = true;
                Ensure(SpinWait.SpinUntil(() => state.Reason == ServerCallCancellationReason.Completed,
                    TimeSpan.FromSeconds(5)), "response claimed before blocked send");
            }
            Ensure(harness.GlobalActiveCalls == 1 && harness.Connection.ActiveCalls == 1 &&
                harness.Connection.PreparedBindings.Snapshot().Users == 1 &&
                logger.Snapshot().DisposeCount == 0,
                "physical call, binding and request scope retained before shutdown");
            if (sendPending)
                Ensure(source.Consumptions == 1, "handler finished but send still owns capacity");
            else
                Ensure(source.Consumptions == 0, "handler still owns original pending result");

            shutdown = stopServer
                ? harness.Server.StopAsync(TimeSpan.Zero).AsTask()
                : harness.Connection.CloseAsync().AsTask();
            Ensure(SpinWait.SpinUntil(() => harness.Connection.ConnectionToken.IsCancellationRequested,
                TimeSpan.FromSeconds(5)), "connection closure reached original loop token");

            if (!sendPending)
            {
                var expected = stopServer ? ServerCallCancellationReason.ServerStopping :
                    ServerCallCancellationReason.ConnectionClosed;
                Ensure(state.Reason == expected, "terminal winner established before handler completes");
                Ensure(harness.GlobalActiveCalls == 1 && harness.Connection.ActiveCalls == 1 &&
                    harness.Connection.PreparedBindings.Snapshot().Users == 1 &&
                    source.Consumptions == 0 && logger.Snapshot().DisposeCount == 0,
                    "shutdown cannot release physical invocation while handler still pending");
                Ensure(!harness.Server.CallsDrainedForDiagnostics.IsCompleted || !stopServer,
                    "forced stop must not signal premature call drain");
                source.Complete();
                published = true;
            }
            // Close/force-stop must fail the pending send rather than allow a late response.
            await shutdown.WaitAsync(TimeSpan.FromSeconds(5));
            Ensure(SpinWait.SpinUntil(() => logger.Snapshot().DisposeCount == 1,
                TimeSpan.FromSeconds(5)), "detached consumer exits after terminal response");
            Ensure(source.Consumptions == 1 && harness.GlobalActiveCalls == 0 &&
                harness.Connection.ActiveCalls == 0 && harness.Connection.CallCancellations.Count == 0 &&
                harness.Connection.PreparedBindings.Snapshot().Users == 0,
                "exactly one source consumption and original capacity/map/binding release");
            if (stopServer)
                await harness.Server.CallsDrainedForDiagnostics.WaitAsync(TimeSpan.FromSeconds(5));
            await harness.Connection.ServiceCleanupTask.WaitAsync(TimeSpan.FromSeconds(5));

            // A held external lease prevents return even after logical and response cleanup.
            Ensure(state.RequestId == requestId && !lease.TryAcquire(),
                "disposed generation rejects new leases but remains physically held");
            for (var index = 0; index < 64; index++)
            {
                var other = ServerCallCancellationState.Rent(9000 + index, default, TimeProvider.System,
                    CancellationToken.None, CancellationToken.None, supportsCooperativeCancellation: false);
                otherRentals.Add(other);
                Ensure(!ReferenceEquals(state, other), "no early re-rent while external lease is held");
            }
            foreach (var name in new[] { "_detachedServer", "_detachedRequestScope",
                "_readyExecutionContext", "_readyConnection", "_readyCancellationMap", "_readyWriter", "_readyMetadata" })
                Ensure(typeof(ServerCallCancellationState).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!
                    .GetValue(state) is null, $"no retained request reference: {name}");
            foreach (var name in new[] { "_detachedResponse", "_detachedBinding", "_readyPacket", "_readyPermit",
                "_readyMethod", "_readyInvokeToken" })
            {
                var field = typeof(ServerCallCancellationState).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;
                Ensure(Equals(field.GetValue(state), Activator.CreateInstance(field.FieldType)),
                    $"no retained value owner: {name}");
            }
            var bytes = new ReadOnlySequence<byte>(output.WrittenMemory);
            while (ProtocolV2FrameParser.TryReadFrame(ref bytes, limits, out var header, out _))
                Ensure(header.RequestId != requestId, "no response emitted after shutdown won");
        }
        finally
        {
            if (!published)
                source.Complete();
            output.ReleaseFlush();
            SpinWait.SpinUntil(() => logger.Snapshot().DisposeCount == 1, TimeSpan.FromSeconds(5));
            lease.ReleaseUse();
            foreach (var other in otherRentals)
                other.Dispose();
            if (shutdown is not null)
                await shutdown.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    private sealed class CompletionScope : IDisposable
    {
        internal TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Dispose() => Finished.TrySetResult();
    }
}
