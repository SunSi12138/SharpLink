using System.IO.Pipelines;
using System.Linq;
using SharpLink.Server;

namespace SharpLink.UnitTests.Server;

public partial class SharpLinkServerInvocationTests
{
    [Test]
    [Arguments(false, false, false)]
    [Arguments(false, true, false)]
    [Arguments(true, false, false)]
    [Arguments(true, true, false)]
    [Arguments(false, false, true)]
    [Arguments(false, true, true)]
    [Arguments(true, false, true)]
    [Arguments(true, true, true)]
    public async Task RetainedBudgetOrCopyFailureDrainsPendingAdmission(
        bool oneWay, bool grantBeforeFailure, bool failCopy)
    {
        var output = new Pipe();
        var stub = new AdmissionProbeStub(oneWay);
        var clock = new AdmissionRollbackClock();
        using var logs = new CaptureLoggerFactory();
        await using var harness = new ServerDispatchHarness(
            stub, output.Writer, 1024, clock, logs, maxRetainedBytes: failCopy ? 1024 : 1);
        harness.Server.EnableAdmissionControl(options =>
        {
            options.Global.UseConcurrency(1);
            options.QueueOneWayCalls = true;
            options.MaxQueuedCalls = 1;
            options.MaxQueuedBytes = 1024;
            options.MaxQueueDelay = TimeSpan.FromSeconds(30);
        });
        var program = harness.Server.CurrentAdmissionProgramForTests!;
        var controller = program.Controller;
        var limiter = controller.GlobalConcurrencyStateForTests!;
        var context = new AdmissionRequestContext(802, 1, RpcMethodKind.Unary, "test", null, null);
        using var holder = (await controller.AcquireAsync(context, 16, false, default, default)).Lease!;
        var calls = harness.Connection.CallCancellations;
        var publish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var timeout = TimeSpan.FromSeconds(5);
        var flags = ProtocolV2FrameFlags.Cancellable | ProtocolV2FrameFlags.Compressed |
                    ProtocolV2FrameFlags.HasTimeBudget;
        if (oneWay)
            flags |= ProtocolV2FrameFlags.OneWay;
        try
        {
            limiter.BeforeWaiterRegistrationForTests = () =>
            {
                // Retire this harness's pool between enqueue and payload copy.
                if (failCopy)
                    harness.Session.RuntimeContext.Buffers.Dispose();
                if (grantBeforeFailure)
                    holder.Dispose();
                else if (!failCopy)
                    clock.FailNextOnCurrentThread();
            };
            program.Kernel.QueueReleaseForTests = released =>
            {
                if (released)
                    return Task.CompletedTask;
                if (grantBeforeFailure)
                {
                    // Win cancellation after the grant but before publishing the receipt.
                    Ensure(calls.TryGetValue(2, out var state) && state.TryCancel(ServerCallCancellationReason.RemoteCancel),
                        "the first terminal reason must be established before the budget rejection");
                    if (!failCopy)
                        clock.FailNextOnCurrentThread();
                }
                return publish.Task;
            };
            var pending = harness.Dispatch(2, flags, TimeSpan.FromMinutes(1)).AsTask();
            var reason = grantBeforeFailure
                ? ServerCallCancellationReason.RemoteCancel
                : ServerCallCancellationReason.AdmissionResourceExhausted;
            Ensure(!pending.IsCompleted && calls.TryGetValue(2, out var waiting) &&
                   waiting.Reason == reason && waiting.InvocationToken.IsCancellationRequested &&
                   controller.ActivePermits == 1 && controller.QueuedCalls == 1,
                "a failed reservation must cancel the wait without replacing an earlier winner");
            publish.TrySetResult();
            await pending.WaitAsync(timeout);
        }
        finally
        {
            publish.TrySetResult();
            limiter.BeforeWaiterRegistrationForTests = null;
            program.Kernel.QueueReleaseForTests = null;
            holder.Dispose();
        }

        Ensure(logs.ErrorEntries.Count(entry => failCopy
                   ? entry.Exception is ObjectDisposedException
                   : ReferenceEquals(entry.Exception, clock.Failure)) == 1,
            "dispatch must observe the original copy or deadline failure after consuming the receipt");
        Ensure(calls.Count == 0 && program.ActiveUses == 0 && program.DuplicateReleaseAttempts == 0 &&
               controller.ActivePermits == 0 && controller.QueuedCalls == 0 && controller.QueuedBytes == 0 &&
               limiter.ActiveCount == 0 && limiter.WaitingCount == 0 && stub.Invocations == 0 &&
               harness.Server.RetainedCompressedBytesForDiagnostics == 0 &&
               harness.Connection.PreparedBindings.Snapshot().Users == 0,
            "budget rejection must drain either the canceled wait or the racing grant exactly once");
        if (!oneWay && !failCopy)
        {
            await harness.Session.FlushSendQueueAsync().AsTask().WaitAsync(timeout);
            var read = await output.Reader.ReadAsync().AsTask().WaitAsync(timeout);
            EnsureResponseFrame(read.Buffer, harness.Session.RuntimeContext.Protocol, 2,
                SharpLinkErrorCode.ResourceExhausted, null);
            output.Reader.AdvanceTo(read.Buffer.End);
        }
        await output.Reader.CompleteAsync();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task PartitionReleaseClockFailureReturnsRemainingDispatchOwners(bool suspend)
    {
        var output = new Pipe();
        var stub = new AdmissionProbeStub(oneWay: true);
        var clock = new AdmissionRollbackClock();
        using var logs = new CaptureLoggerFactory();
        await using var harness = new ServerDispatchHarness(stub, output.Writer, 1024, clock, logs);
        var calls = harness.Connection.CallCancellations;
        // A second cleanup fault must not replace the partition clock error
        // or prevent the decoded byte charge from being returned.
        var writer = new ReservationWriter(fail: suspend);
        var governor = new ServerResourceGovernor(1, 1024, 1024);
        harness.Server.EnableAdmissionControl(options => options.UsePartition(_ =>
        {
            if (calls.TryGetValue(1, out var state))
            {
                Ensure(governor.TryReserveDecodedBytes(64), "the test must own decoded bytes");
                state.AttachPayloadOwner(harness.Session.RuntimeContext.Buffers, writer);
                state.AttachDecodedBytes(governor, 64);
            }
            return "partition";
        }, rule => rule.UseConcurrency(1)));
        var program = harness.Server.CurrentAdmissionProgramForTests!;
        var controller = program.Controller;
        // The final partition release samples idle time after removing the call,
        // while the dispatch permit and admission usage are still held.
        clock.FailWhen = () => calls.Count == 0 && controller.ActivePermits == 1 && harness.GlobalActiveCalls == 1;
        const ProtocolV2FrameFlags flags = ProtocolV2FrameFlags.OneWay | ProtocolV2FrameFlags.Cancellable;
        if (!suspend)
            stub.Holder.Complete();
        var pending = harness.Dispatch(1, flags);
        if (suspend)
            stub.Holder.Complete();
        await pending.AsTask().WaitAsync(TimeSpan.FromSeconds(5));

        Ensure(logs.ErrorEntries.Count(entry => ReferenceEquals(entry.Exception, clock.Failure)) == 1,
            "a cleanup failure must reach the dispatch observer once the handler has completed");
        Ensure(stub.Holder.Consumptions == 1 && writer.Returns == 1 && governor.DecodedBytesInFlight == 0 &&
               calls.Count == 0 && controller.ActivePermits == 0 && program.ActiveUses == 0 &&
               program.DuplicateReleaseAttempts == 0 && harness.Connection.ActiveCalls == 0 &&
               harness.GlobalActiveCalls == 0 && harness.Connection.PreparedBindings.Snapshot().Users == 0,
            "partition release failure must still release payload, decoded bytes, program and request owners");

        await harness.Dispatch(2, flags).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Ensure(stub.Invocations == 2 && stub.Follower.Consumptions == 1 && controller.ActivePermits == 0 &&
               calls.Count == 0 && program.ActiveUses == 0 && harness.GlobalActiveCalls == 0,
            "the same partition must accept another request after the fault");
        await output.Reader.CompleteAsync();
    }

    private sealed class AdmissionRollbackClock : TimeProvider
    {
        internal InvalidOperationException Failure { get; } = new("admission rollback clock failure");
        internal Func<bool>? FailWhen { get; set; }

        internal void FailNextOnCurrentThread()
        {
            var threadId = Environment.CurrentManagedThreadId;
            FailWhen = () => threadId == Environment.CurrentManagedThreadId;
        }

        public override long GetTimestamp()
        {
            if (FailWhen?.Invoke() != true)
                return base.GetTimestamp();
            FailWhen = null;
            throw Failure;
        }
    }
}
