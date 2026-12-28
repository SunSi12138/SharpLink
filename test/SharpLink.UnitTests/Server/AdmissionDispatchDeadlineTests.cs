using System.IO.Pipelines;
using SharpLink.Server;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.UnitTests.Server;

public partial class SharpLinkServerInvocationTests
{
    [Test]
    public async Task QueuedGrantPreservesStreamExhaustionBeforeDispatchDeadline()
    {
        var clock = new ManualTimeProvider();
        var output = new Pipe();
        var stub = new QueuedStreamCapacityStub();
        await using var harness = new ServerDispatchHarness(stub, output.Writer, 1024, clock,
            maxConcurrentStreams: 1, maxPreAdmissionStreamBytes: sizeof(int));
        harness.Server.EnableAdmissionControl(options =>
        {
            options.Global.UseConcurrency(1);
            options.MaxQueuedCalls = 1;
            options.MaxQueuedBytes = 1024;
            options.MaxQueueDelay = TimeSpan.FromSeconds(30);
        }).RequirePublished();
        var program = harness.Server.CurrentAdmissionProgramForTests!;
        var controller = program.Controller;
        var limiter = controller.GlobalConcurrencyStateForTests!;
        var streams = harness.Session.StreamManager;
        var calls = harness.Connection.CallCancellations;
        var budget = TimeSpan.FromSeconds(1);
        var timeout = TimeSpan.FromSeconds(5);
        using var holder = limiter.AttemptAcquire(1);
        var granted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var publish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        program.Kernel.QueueReleaseForTests = released =>
        {
            if (released)
                return Task.CompletedTask;
            granted.TrySetResult();
            return publish.Task;
        };
        const ProtocolV2FrameFlags flags = ProtocolV2FrameFlags.Cancellable | ProtocolV2FrameFlags.HasTimeBudget;
        var pending = harness.Dispatch(1, flags, budget).AsTask();
        try
        {
            Ensure(!pending.IsCompleted && limiter.WaitingCount == 1 && streams.ActiveStreamCount == 1,
                "the queued request must have its own pre-admission route");
            holder.Dispose();
            await granted.Task.WaitAsync(timeout);
            Ensure(controller.ActivePermits == 1 && controller.QueuedCalls == 1 && !pending.IsCompleted,
                "the queue must hold a successful grant before publishing its decision");

            var chunk = new ReadOnlySequence<byte>(new byte[sizeof(int)]);
            await streams.DispatchChunkAsync(1, 1, chunk);
            Ensure(harness.Server.PreAdmissionStreamBytesForDiagnostics == sizeof(int),
                "the first item must occupy the stream budget");
            await streams.DispatchChunkAsync(1, 1, chunk);
            Ensure(calls.TryGetValue(1, out var waiting) && waiting.InvocationToken.IsCancellationRequested &&
                   waiting.Reason == ServerCallCancellationReason.PreAdmissionStreamResourceExhausted,
                "the second item must win cancellation before the deadline");
            clock.AdvanceWithoutRunningTimers(budget);
        }
        finally
        {
            publish.TrySetResult();
            program.Kernel.QueueReleaseForTests = null;
            stub.Release.TrySetResult();
        }
        await pending.WaitAsync(timeout);
        var error = await ReadSingleDispatchErrorAsync(harness.Session, output.Reader, timeout);
        Ensure(error.Code == SharpLinkErrorCode.ResourceExhausted &&
               error.DetailCode == SharpLinkErrorDetails.ResourceExhausted.ServerPreAdmissionStreamBytes,
            $"expiry after stream exhaustion must preserve the wire error and detail, received {error}");
        Ensure(stub.Invocations == 0 && calls.Count == 0 && controller.ActivePermits == 0 &&
               controller.QueuedCalls == 0 && controller.QueuedBytes == 0 && limiter.ActiveCount == 0 &&
               limiter.WaitingCount == 0 && program.ActiveUses == 0 && program.DuplicateReleaseAttempts == 0 &&
               streams.ActiveStreamCount == 0 && harness.Server.PreAdmissionStreamBytesForDiagnostics == 0 &&
               harness.Connection.PreparedBindings.Snapshot().Users == 0,
            "the grant, retained stream bytes and request owners must retire without invoking the handler");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DirectGrantArbitratesCancellationBeforeDispatchDeadline(bool cancelFirst)
    {
        var clock = new ManualTimeProvider();
        var output = new Pipe();
        var stub = new AdmissionProbeStub(oneWay: false);
        stub.Holder.Complete();
        await using var harness = new ServerDispatchHarness(stub, output.Writer, 1024, clock);
        var calls = harness.Connection.CallCancellations;
        var budget = TimeSpan.FromSeconds(1);
        harness.Server.EnableAdmissionControl(options => options.UsePartition(_ =>
        {
            // The direct grant runs this selector after tracking, before the invocation deadline check.
            if (cancelFirst)
                Ensure(calls.TryGetValue(1, out var call) && call.TryCancel(ServerCallCancellationReason.RemoteCancel),
                    "remote cancellation must win before expiry");
            clock.AdvanceWithoutRunningTimers(budget);
            return "partition";
        }, rule => rule.UseConcurrency(1))).RequirePublished();
        var program = harness.Server.CurrentAdmissionProgramForTests!;
        var timeout = TimeSpan.FromSeconds(5);
        const ProtocolV2FrameFlags flags = ProtocolV2FrameFlags.Cancellable | ProtocolV2FrameFlags.HasTimeBudget;
        await harness.Dispatch(1, flags, budget).AsTask().WaitAsync(timeout);
        var error = await ReadSingleDispatchErrorAsync(harness.Session, output.Reader, timeout);
        Ensure(cancelFirst
                ? error.Code == SharpLinkErrorCode.Cancelled
                : error.Code == SharpLinkErrorCode.DeadlineExceeded && error.Message == "Request deadline exceeded before dispatch.",
            $"the invocation boundary must report the first terminal, received {error}");
        Ensure(stub.Invocations == 0 && calls.Count == 0 && program.ActiveUses == 0 &&
               program.Controller.ActivePermits == 0 && harness.GlobalActiveCalls == 0 &&
               harness.Connection.ActiveCalls == 0 && harness.Connection.PreparedBindings.Snapshot().Users == 0,
            "dispatch must release the reservation and admission owners without invoking the handler");
    }

    [Test]
    public async Task ExpiredDispatchStillReleasesOwnersWhenStreamDrainThrows()
    {
        var clock = new ManualTimeProvider();
        var output = new Pipe();
        using var logger = new CaptureLoggerFactory();
        var stub = new AdmissionProbeStub(oneWay: false);
        stub.Holder.Complete();
        await using var harness = new ServerDispatchHarness(stub, output.Writer, 1024, clock, loggerFactory: logger);
        var dispatcher = new ThrowOnExpirationDispatcher();
        var budget = TimeSpan.FromSeconds(1);
        harness.Server.EnableAdmissionControl(options =>
        {
            options.Global.UseConcurrency(1);
            options.UsePartition(_ =>
            {
                // Inject a throwing receive route after reservation but before activation.
                harness.Session.StreamManager.Register(1, 1, dispatcher);
                clock.AdvanceWithoutRunningTimers(budget);
                return "partition";
            }, rule => rule.UseConcurrency(1));
        }).RequirePublished();
        const ProtocolV2FrameFlags flags = ProtocolV2FrameFlags.Cancellable | ProtocolV2FrameFlags.HasTimeBudget;
        await harness.Dispatch(1, flags, budget).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Ensure(stub.Invocations == 0 && dispatcher.Completions == 1 &&
               dispatcher.Error is SharpLinkException { Code: SharpLinkErrorCode.DeadlineExceeded } &&
               harness.Session.StreamManager.ActiveStreamCount == 0,
            "expiration must retire the input once without running the handler");
        EnsureFailedDispatchReleased(harness, logger, dispatcher.Failure);
        await output.Reader.CompleteAsync();
    }

    private sealed class ThrowOnExpirationDispatcher : IStreamDispatcher
    {
        internal Exception Failure { get; } = new InvalidOperationException("input completion failed");
        internal Exception? Error { get; private set; }
        internal int Completions { get; private set; }

        public ValueTask DispatchAsync(ReadOnlySequence<byte> payload) => throw new NotSupportedException();
        public void Complete(bool isError, string? errorMessage) => throw new NotSupportedException();

        public void Complete(Exception? exception)
        {
            Completions++;
            Error = exception;
            throw Failure;
        }
    }

    private static async Task<ProtocolV2Error> ReadSingleDispatchErrorAsync(
        RpcSession session, PipeReader reader, TimeSpan timeout)
    {
        await session.FlushSendQueueAsync().AsTask().WaitAsync(timeout);
        var read = await reader.ReadAsync().AsTask().WaitAsync(timeout);
        try
        {
            var limits = session.RuntimeContext.Protocol;
            var remaining = read.Buffer;
            Ensure(ProtocolV2FrameParser.TryReadFrame(ref remaining, limits, out var header, out var payload) &&
                   header.RequestId == 1 && header.Type == ProtocolV2FrameType.Response &&
                   (header.Flags & ProtocolV2FrameFlags.Error) != 0 && remaining.IsEmpty,
                "dispatch must emit exactly one error response for this request");
            return ProtocolV2PayloadCodec.ReadError(payload, header.Flags, limits.MaxErrorMessageBytes);
        }
        finally
        {
            reader.AdvanceTo(read.Buffer.End);
            await reader.CompleteAsync();
        }
    }
}
