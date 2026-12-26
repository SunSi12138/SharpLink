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
        var stub = new AdmissionDeadlineStub(clientStreaming: true);
        await using var harness = new ServerDispatchHarness(stub, output.Writer, 1024, clock,
            maxPreAdmissionStreamBytes: sizeof(int));
        harness.Server.EnableAdmissionControl(options =>
        {
            options.Global.UseConcurrency(1);
            options.MaxQueuedCalls = 1;
            options.MaxQueuedBytes = 1024;
            options.MaxQueueDelay = TimeSpan.FromSeconds(30);
        });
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
        var stub = new AdmissionDeadlineStub(clientStreaming: false);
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
        }, rule => rule.UseConcurrency(1)));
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

    private sealed class AdmissionDeadlineStub(bool clientStreaming) : IRpcStub
    {
        public long InterfaceHash => 803;
        internal int Invocations { get; private set; }

        public bool TryPrepareMethod(long methodId, out RpcGeneratedPreparedMethod method)
        {
            method = methodId == 1
                ? new(new RpcMethodDescriptor(InterfaceHash, methodId,
                    clientStreaming ? RpcMethodKind.ClientStreaming : RpcMethodKind.Unary,
                    false, clientStreaming, false, null, ClientStreamCount: clientStreaming ? 1 : 0)
                { SupportsCancellation = true }, Execute)
                : default;
            return methodId == 1;
        }

        private ValueTask Execute(object service, IRpcGeneratedServerBridge bridge, in RpcMethodDescriptor method,
            long requestId, ReadOnlySequence<byte> args, IBufferWriter<byte>? output,
            CancellationToken cancellationToken, in RpcGeneratedEntryDeadline entryDeadline)
        {
            Invocations++;
            return ValueTask.CompletedTask;
        }
    }
}
