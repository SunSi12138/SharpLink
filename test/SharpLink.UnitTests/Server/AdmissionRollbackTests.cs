using System.IO.Pipelines;
using System.Linq;
using SharpLink.Server;
using SharpLink.UnitTests.Runtime;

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
        }).RequirePublished();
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
                grantBeforeFailure ? SharpLinkErrorCode.Cancelled : SharpLinkErrorCode.ResourceExhausted, null);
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
        }, rule => rule.UseConcurrency(1))).RequirePublished();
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

    [Test]
    public async Task RetainedBudgetRejectionHonorsDeadlineCrossedDuringEnqueue()
    {
        var output = new Pipe();
        var clock = new ManualTimeProvider();
        var stub = new AdmissionProbeStub(oneWay: false);
        await using var harness = new ServerDispatchHarness(stub, output.Writer, 1024, clock, maxRetainedBytes: 1);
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
        using var holder = limiter.AttemptAcquire(1);
        var budget = TimeSpan.FromSeconds(1);
        var timeout = TimeSpan.FromSeconds(5);
        const ProtocolV2FrameFlags flags = ProtocolV2FrameFlags.Cancellable |
            ProtocolV2FrameFlags.Compressed | ProtocolV2FrameFlags.HasTimeBudget;
        // Reach the exact deadline after reserving the queue. Neither timer has
        // fired, so the budget rollback itself must arbitrate the terminal.
        limiter.BeforeWaiterRegistrationForTests = () => clock.AdvanceWithoutRunningTimers(budget);
        try { await harness.Dispatch(1, flags, budget).AsTask().WaitAsync(timeout); }
        finally
        {
            limiter.BeforeWaiterRegistrationForTests = null;
            holder.Dispose();
        }
        await harness.Session.FlushSendQueueAsync().AsTask().WaitAsync(timeout);
        var read = await output.Reader.ReadAsync().AsTask().WaitAsync(timeout);
        EnsureResponseFrame(read.Buffer, harness.Session.RuntimeContext.Protocol, 1, SharpLinkErrorCode.DeadlineExceeded, null);
        output.Reader.AdvanceTo(read.Buffer.End);
        Ensure(clock.GetTimestamp() == budget.Ticks && stub.Invocations == 0 && controller.ActivePermits == 0 &&
               controller.QueuedCalls == 0 && controller.QueuedBytes == 0 && limiter.WaitingCount == 0 &&
               limiter.ActiveCount == 0 && program.ActiveUses == 0 && program.DuplicateReleaseAttempts == 0 &&
               harness.Connection.CallCancellations.Count == 0 && harness.Connection.PreparedBindings.Snapshot().Users == 0,
            "expiry must cancel the waiter, return its charge and release the tracked call");
        await output.Reader.CompleteAsync();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AdmissionDeadlineRegistrationFailureRetractsPublishedCall(bool oneWay)
    {
        var output = new Pipe();
        var clock = new AdmissionRollbackClock();
        using var logs = new CaptureLoggerFactory();
        var stub = new AdmissionProbeStub(oneWay);
        await using var harness = new ServerDispatchHarness(stub, output.Writer, 1024, clock, logs);
        harness.Server.UpdateCallCapacity(1, 1).RequirePublished();
        harness.Server.EnableAdmissionControl(options => options.Global.UseConcurrency(1)).RequirePublished();
        var program = harness.Server.CurrentAdmissionProgramForTests!;
        var calls = harness.Connection.CallCancellations;
        ServerCallCancellationLease published = default;
        clock.FailWhen = () =>
        {
            if (!calls.TryGetValue(1, out var state))
                return false;
            published = state.CaptureLease(1);
            return true;
        };
        var flags = ProtocolV2FrameFlags.Cancellable | ProtocolV2FrameFlags.HasTimeBudget;
        if (oneWay)
            flags |= ProtocolV2FrameFlags.OneWay;
        var timeout = TimeSpan.FromSeconds(5);
        await harness.Dispatch(1, flags, TimeSpan.FromMinutes(1)).AsTask().WaitAsync(timeout);
        Ensure(published.RequestId == 1 && !published.TryAcquire() && calls.Count == 0 && stub.Invocations == 0 &&
               logs.ErrorEntries.Count(entry => ReferenceEquals(entry.Exception, clock.Failure)) == 1 &&
               program.Controller.ActivePermits == 0 && program.ActiveUses == 0 &&
               program.DuplicateReleaseAttempts == 0 && harness.Connection.PreparedBindings.Snapshot().Users == 0,
            "failed deadline registration must retire the published generation and preserve the clock error");
        Ensure(harness.GlobalActiveCalls == 0 && harness.Connection.ActiveCalls == 0 &&
               harness.Server.ActiveDecodeCountForDiagnostics == 0 && harness.Server.DecodedBytesInFlightForDiagnostics == 0,
            "failed deadline registration must leave call and decode capacity available");
        stub.Holder.Complete();
        await harness.Dispatch(2, flags, TimeSpan.FromSeconds(10)).AsTask().WaitAsync(timeout);
        Ensure(stub.Invocations == 1 && stub.Holder.Consumptions == 1 && calls.Count == 0 && program.ActiveUses == 0 &&
               harness.GlobalActiveCalls == 0 && harness.Connection.ActiveCalls == 0,
            "a subsequent timed request must be able to use and return the only slot");
        await harness.Session.FlushSendQueueAsync().AsTask().WaitAsync(timeout);
        await output.Reader.CompleteAsync();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task SynchronousOneWayServiceAndLoggerFailureRetireAllOwners(bool queue)
    {
        var output = new Pipe();
        var failure = new InvalidOperationException("one-way logger failed");
        using var logs = new CaptureLoggerFactory { OneWayLogFailure = failure };
        var attempts = 0;
        var stub = new AdmissionProbeStub(oneWay: true, onInvoke: () =>
        {
            if (++attempts == 1)
                throw new InvalidOperationException("synchronous service failure");
        });
        stub.Holder.Complete();
        await using var harness = new ServerDispatchHarness(stub, output.Writer, 1024, loggerFactory: logs);
        harness.Server.EnableAdmissionControl(options =>
        {
            options.Global.UseConcurrency(1);
            options.QueueOneWayCalls = true;
            options.MaxQueuedCalls = 1;
            options.MaxQueuedBytes = 1024;
            options.MaxQueueDelay = TimeSpan.FromSeconds(30);
        }).RequirePublished();
        var program = harness.Server.CurrentAdmissionProgramForTests!;
        var controller = program.Controller;
        var limiter = controller.GlobalConcurrencyStateForTests!;
        const ProtocolV2FrameFlags flags = ProtocolV2FrameFlags.OneWay | ProtocolV2FrameFlags.Cancellable;
        using var holder = queue ? limiter.AttemptAcquire(1) : null;
        var first = harness.Dispatch(1, flags);
        if (queue)
        {
            Ensure(!first.IsCompleted && limiter.WaitingCount == 1 && controller.QueuedCalls == 1,
                "the queued case must enter the admitted continuation");
            holder!.Dispose();
        }
        var timeout = TimeSpan.FromSeconds(5);
        await first.AsTask().WaitAsync(timeout);
        Ensure(attempts == 1 && logs.ErrorEntries.Count(entry => ReferenceEquals(entry.Exception, failure)) == 1 &&
               harness.GlobalActiveCalls == 0 && harness.Connection.ActiveCalls == 0 &&
               harness.Connection.CallCancellations.Count == 0 && harness.Connection.PreparedBindings.Snapshot().Users == 0 &&
               limiter.ActiveCount == 0 && limiter.WaitingCount == 0 && controller.ActivePermits == 0 &&
               controller.QueuedCalls == 0 && controller.QueuedBytes == 0 && program.ActiveUses == 0 &&
               program.DuplicateReleaseAttempts == 0,
            "a logging failure must be observed after releasing each dispatch and admission owner exactly once");
        await harness.Dispatch(2, flags).AsTask().WaitAsync(timeout);
        Ensure(attempts == 2 && stub.Holder.Consumptions == 1 && controller.ActivePermits == 0 &&
               harness.GlobalActiveCalls == 0 && program.ActiveUses == 0,
            "a subsequent one-way request must be admitted and completed");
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
