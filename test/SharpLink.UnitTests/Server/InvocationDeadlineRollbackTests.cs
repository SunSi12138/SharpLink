using System.Buffers.Binary;
using System.IO.Pipelines;
using SharpLink.Server;

namespace SharpLink.UnitTests.Server;

public partial class SharpLinkServerInvocationTests
{
    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task InvocationClockFailureReleasesPlainReservationAndPreservesRequestBoundary(
        bool protocolViolation, bool failDrain)
    {
        var output = new Pipe();
        var clock = new AdmissionRollbackClock();
        var violations = 0;
        using var logs = new CaptureLoggerFactory
        {
            OnLog = (id, _) =>
            {
                if (id == LogEvents.Connection.ProtocolViolation)
                    violations++;
            }
        };
        var stub = new AdmissionProbeStub(oneWay: false);
        stub.Holder.Complete();
        await using var harness = new ServerDispatchHarness(stub, output.Writer, 1024, clock, logs);
        harness.Server.UpdateCallCapacity(1, 1).RequirePublished();
        var dispatcher = new ThrowOnExpirationDispatcher();
        if (failDrain)
            harness.Session.StreamManager.Register(1, 1, dispatcher);
        clock.FailWhen = () =>
        {
            if (harness.Connection.ActiveCalls == 0)
                return false;
            if (!protocolViolation)
                return true;
            clock.FailWhen = null;
            throw new SharpLinkProtocolViolationException(ProtocolViolationReason.MalformedFrame, "clock failure");
        };

        const ProtocolV2FrameFlags flags = ProtocolV2FrameFlags.HasTimeBudget;
        var budget = TimeSpan.FromMinutes(1);
        var timeout = TimeSpan.FromSeconds(5);
        await harness.Dispatch(1, flags, budget).AsTask().WaitAsync(timeout);
        Ensure(stub.Invocations == 0 && harness.GlobalActiveCalls == 0 && harness.Connection.ActiveCalls == 0 &&
               harness.Connection.CallCancellations.Count == 0 && harness.Connection.PreparedBindings.Snapshot().Users == 0,
            "a clock failure before activation must release the plain reservation and binding");
        if (protocolViolation)
        {
            if (failDrain)
                Ensure(dispatcher.Completions == 1 &&
                       dispatcher.Error is SharpLinkProtocolViolationException { Reason: ProtocolViolationReason.MalformedFrame } &&
                       harness.Session.StreamManager.ActiveStreamCount == 0,
                    "the original violation must reach the input before cleanup fails");
            Ensure(violations == 1 && logs.ErrorEntries.Count == 0 &&
                   harness.Connection.LifecycleState == ServerConnectionLifecycleState.Closed,
                "a synchronous protocol violation must reach the request loop's close path");
        }
        else
        {
            Ensure(violations == 0 && logs.ErrorEntries is [{ EventId.Id: LogEvents.Rpc.DispatchFailed } entry] &&
                   ReferenceEquals(entry.Exception, clock.Failure),
                "the dispatch observer must receive the original clock failure once");
            await harness.Dispatch(2, flags, budget).AsTask().WaitAsync(timeout);
            Ensure(stub.Invocations == 1 && stub.Holder.Consumptions == 1 && harness.GlobalActiveCalls == 0,
                "the next timed request must be able to use the only slot");
            await harness.Session.FlushSendQueueAsync().AsTask().WaitAsync(timeout);
        }
        await output.Reader.CompleteAsync();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task InvocationClockFailureAfterDecodeReturnsPayloadAndAdmission(bool failDrain)
    {
        var output = new Pipe();
        var clock = new AdmissionRollbackClock();
        using var logs = new CaptureLoggerFactory();
        var stub = new AdmissionProbeStub(oneWay: false);
        // Arm after deadline registration. The decoded envelope reuses the original deadline,
        // so the next clock read belongs to the pre-activation check.
        var provider = new TerminalLoopCompressionProvider { BeforeOutput = clock.FailNextOnCurrentThread };
        await using var harness = new ServerDispatchHarness(stub, output.Writer, 1024, clock, logs, compression: provider);
        harness.Server.EnableAdmissionControl(options => options.Global.UseConcurrency(1)).RequirePublished();
        var dispatcher = new ThrowOnExpirationDispatcher();
        if (failDrain)
            harness.Session.StreamManager.Register(1, 1, dispatcher);

        const int prefix = ProtocolV3Constants.RequestPrefixBytes + sizeof(long);
        var payload = new byte[prefix + sizeof(uint) + 1];
        BinaryPrimitives.WriteInt64LittleEndian(payload.AsSpan(ProtocolV3Constants.RequestPrefixBytes),
            TimeSpan.FromMinutes(1).Ticks);
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(prefix), 64);
        const ProtocolV2FrameFlags flags = ProtocolV2FrameFlags.Compressed | ProtocolV2FrameFlags.HasTimeBudget;
        await harness.DispatchPreparedPayload(1, payload, flags).WaitAsync(TimeSpan.FromSeconds(5));

        Ensure(stub.Invocations == 0 && provider.DecompressCount == 1 && provider.DecodedOwner is { } owner &&
               harness.Session.RuntimeContext.Buffers.CountRetainedCopiesForTests(owner) == 1 &&
               harness.Server.ActiveDecodeCountForDiagnostics == 0 && harness.Server.DecodedBytesInFlightForDiagnostics == 0 &&
               harness.Server.RetainedCompressedBytesForDiagnostics == 0,
            "the failed deadline read must return the untransferred payload and all decode charges");
        Ensure(logs.ErrorEntries is [{ EventId.Id: LogEvents.Rpc.DispatchFailed }],
            "the request observer must log exactly one dispatch failure");
        var failure = logs.ErrorEntries[0].Exception;
        if (failDrain)
        {
            Ensure(dispatcher.Completions == 1 && ReferenceEquals(dispatcher.Error, clock.Failure) &&
                   harness.Session.StreamManager.ActiveStreamCount == 0 &&
                   failure is AggregateException { InnerExceptions: [var primary, var cleanup] } &&
                   ReferenceEquals(primary, clock.Failure) && ReferenceEquals(cleanup, dispatcher.Failure),
                "the stream must receive the clock failure and its own failure must follow it");
        }
        else
            Ensure(ReferenceEquals(failure, clock.Failure), "successful cleanup must preserve the clock exception");
        EnsureFailedDispatchReleased(harness, logs, failure!);
        Ensure(!output.Reader.TryRead(out _), "a failed deadline read must not send a response");
        await output.Reader.CompleteAsync();
    }
}
