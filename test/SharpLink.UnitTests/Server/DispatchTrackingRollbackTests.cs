using System.IO.Pipelines;
using System.Linq;
using SharpLink.Server;

namespace SharpLink.UnitTests.Server;

public partial class SharpLinkServerInvocationTests
{
    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(true, true)]
    public async Task DirectTrackingFailureReleasesCallAndPermit(bool oneWay, bool compressed)
    {
        var output = new Pipe();
        var clock = new AdmissionRollbackClock();
        using var logs = new CaptureLoggerFactory();
        var stub = new AdmissionProbeStub(oneWay);
        await using var harness = new ServerDispatchHarness(stub, output.Writer, 1024, clock, logs);
        harness.Server.UpdateCallCapacity(1, 1).RequirePublished();
        var calls = harness.Connection.CallCancellations;
        ServerCallCancellationLease published = default;
        clock.FailWhen = () =>
        {
            if (!calls.TryGetValue(1, out var state))
                return false;
            published = state.CaptureLease(1);
            return true;
        };

        var flags = ProtocolV2FrameFlags.HasTimeBudget | ProtocolV2FrameFlags.Cancellable;
        if (oneWay)
            flags |= ProtocolV2FrameFlags.OneWay;
        // Tracking must fail before the decoder even reads the compressed length.
        var firstFlags = compressed ? flags | ProtocolV2FrameFlags.Compressed : flags;
        var timeout = TimeSpan.FromSeconds(5);
        await harness.Dispatch(1, firstFlags, TimeSpan.FromMinutes(1)).AsTask().WaitAsync(timeout);
        Ensure(published.RequestId == 1 && stub.Invocations == 0 &&
               logs.ErrorEntries.Count(entry => ReferenceEquals(entry.Exception, clock.Failure)) == 1,
            "registration must surface the original deadline failure exactly once before invocation");
        Ensure(calls.Count == 0 && !published.TryAcquire() && harness.GlobalActiveCalls == 0 &&
               harness.Connection.ActiveCalls == 0 && harness.Connection.PreparedBindings.Snapshot().Users == 0 &&
               harness.Server.ActiveDecodeCountForDiagnostics == 0 && harness.Server.DecodedBytesInFlightForDiagnostics == 0,
            "failed tracking must retract the published generation and return the reserved or active permit");

        stub.Holder.Complete();
        await harness.Dispatch(2, flags, TimeSpan.FromSeconds(10)).AsTask().WaitAsync(timeout);
        Ensure(stub.Invocations == 1 && stub.Holder.Consumptions == 1 && calls.Count == 0 &&
               harness.GlobalActiveCalls == 0 && harness.Connection.ActiveCalls == 0,
            "a subsequent timed call must be able to take the only dispatch slot");
        await harness.Session.FlushSendQueueAsync().AsTask().WaitAsync(timeout);
        await output.Reader.CompleteAsync();
    }

    [Test]
    public async Task DirectTrackingFailurePreservesReplacementOnStreamRegistration()
    {
        var output = new Pipe();
        var clock = new AdmissionRollbackClock();
        using var logs = new CaptureLoggerFactory();
        var stub = new QueuedStreamCapacityStub();
        await using var harness = new ServerDispatchHarness(stub, output.Writer, 1024, clock, logs);
        var calls = harness.Connection.CallCancellations;
        using var replacement = ServerCallCancellationState.Rent(
            1, default, clock, default, default, supportsCooperativeCancellation: false);
        ServerCallCancellationLease published = default;
        clock.FailWhen = () =>
        {
            if (!calls.TryGetValue(1, out var state))
                return false;
            published = state.CaptureLease(1);
            calls.Set(1, replacement);
            return true;
        };

        try
        {
            // The stream alone requires tracking. No cooperative invocation token was requested.
            await harness.Dispatch(1, ProtocolV2FrameFlags.HasTimeBudget, TimeSpan.FromMinutes(1))
                .AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Ensure(published.RequestId == 1 && !published.TryAcquire() && calls.Count == 1 &&
                   calls.TryGetValue(1, out var current) && ReferenceEquals(current, replacement) &&
                   replacement.CaptureLease(1).TryAcquire(),
                "rollback must retire the failed generation without touching its replacement");
            replacement.ReleaseUse();
            Ensure(stub.Invocations == 0 && harness.GlobalActiveCalls == 0 && harness.Connection.ActiveCalls == 0 &&
                   harness.Connection.PreparedBindings.Snapshot().Users == 0 &&
                   logs.ErrorEntries.Count(entry => ReferenceEquals(entry.Exception, clock.Failure)) == 1,
                "stream tracking failure must release the active permit and preserve the clock exception");
        }
        finally
        {
            calls.TryRemove(1, replacement);
            stub.Release.TrySetResult();
        }
        await output.Reader.CompleteAsync();
    }
}
