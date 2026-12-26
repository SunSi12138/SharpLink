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
    public Task DirectTrackingFailureReleasesCallAndPermit(bool oneWay, bool compressed)
        => VerifyTrackingFailureAsync(oneWay, compressed, admission: false);

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public Task AdmissionDeadlineRegistrationFailureRetractsPublishedCall(bool oneWay)
        => VerifyTrackingFailureAsync(oneWay, compressed: false, admission: true);

    private static async Task VerifyTrackingFailureAsync(bool oneWay, bool compressed, bool admission)
    {
        var output = new Pipe();
        var clock = new TrackingFailureClock();
        using var logs = new CaptureLoggerFactory();
        var stub = new TrackingRollbackStub(oneWay ? RpcMethodKind.OneWay : RpcMethodKind.Unary);
        await using var harness = new ServerDispatchHarness(stub, output.Writer, 1024, clock, logs);
        harness.Server.UpdateCallCapacity(1, 1);
        if (admission)
            harness.Server.EnableAdmissionControl(options => options.Global.UseConcurrency(1));
        var program = harness.Server.CurrentAdmissionProgramForTests;
        var calls = harness.Connection.CallCancellations;
        clock.FailAfterPublication(calls);

        var flags = ProtocolV2FrameFlags.HasTimeBudget | ProtocolV2FrameFlags.Cancellable;
        if (oneWay)
            flags |= ProtocolV2FrameFlags.OneWay;
        // Tracking must fail before the decoder even reads the compressed length.
        var firstFlags = compressed ? flags | ProtocolV2FrameFlags.Compressed : flags;
        var timeout = TimeSpan.FromSeconds(5);
        await harness.Dispatch(1, firstFlags, TimeSpan.FromMinutes(1)).AsTask().WaitAsync(timeout);
        Ensure(clock.Published.RequestId == 1 && stub.Invocations == 0 &&
               logs.ErrorEntries.Count(entry => ReferenceEquals(entry.Exception, clock.Failure)) == 1,
            "registration must surface the original deadline failure exactly once before invocation");
        Ensure(calls.Count == 0 && !clock.Published.TryAcquire() && harness.GlobalActiveCalls == 0 &&
               harness.Connection.ActiveCalls == 0 && harness.Connection.PreparedBindings.Snapshot().Users == 0 &&
               harness.Server.ActiveDecodeCountForDiagnostics == 0 && harness.Server.DecodedBytesInFlightForDiagnostics == 0,
            "failed tracking must retract the published generation and return the reserved or active permit");
        Ensure(!admission || (program is not null && program.Controller.ActivePermits == 0 &&
               program.ActiveUses == 0 && program.DuplicateReleaseAttempts == 0),
            "failed deadline registration must release the admission program exactly once");

        await harness.Dispatch(2, flags, TimeSpan.FromSeconds(10)).AsTask().WaitAsync(timeout);
        Ensure(stub.Invocations == 1 && calls.Count == 0 &&
               harness.GlobalActiveCalls == 0 && harness.Connection.ActiveCalls == 0,
            "a subsequent timed call must be able to take the only dispatch slot");
        await harness.Session.FlushSendQueueAsync().AsTask().WaitAsync(timeout);
        await output.Reader.CompleteAsync();
    }

    [Test]
    public async Task DirectTrackingFailurePreservesReplacementOnStreamRegistration()
    {
        var output = new Pipe();
        var clock = new TrackingFailureClock();
        using var logs = new CaptureLoggerFactory();
        var stub = new TrackingRollbackStub(RpcMethodKind.ClientStreaming);
        await using var harness = new ServerDispatchHarness(stub, output.Writer, 1024, clock, logs);
        var calls = harness.Connection.CallCancellations;
        using var replacement = ServerCallCancellationState.Rent(
            1, default, clock, default, default, supportsCooperativeCancellation: false);
        clock.FailAfterPublication(calls, replacement);
        try
        {
            // The stream alone requires tracking. No cooperative invocation token was requested.
            await harness.Dispatch(1, ProtocolV2FrameFlags.HasTimeBudget, TimeSpan.FromMinutes(1))
                .AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Ensure(clock.Published.RequestId == 1 && !clock.Published.TryAcquire() && calls.Count == 1 &&
                   calls.TryGetValue(1, out var current) && ReferenceEquals(current, replacement) &&
                   replacement.CaptureLease(1).TryAcquire(),
                "rollback must retire the failed generation without touching its replacement");
            replacement.ReleaseUse();
            Ensure(stub.Invocations == 0 && harness.GlobalActiveCalls == 0 && harness.Connection.ActiveCalls == 0 &&
                   harness.Connection.PreparedBindings.Snapshot().Users == 0 &&
                   logs.ErrorEntries.Count(entry => ReferenceEquals(entry.Exception, clock.Failure)) == 1,
                "stream tracking failure must release the active permit and preserve the clock exception");
        }
        finally { calls.TryRemove(1, replacement); }
        await output.Reader.CompleteAsync();
    }

    private sealed class TrackingFailureClock : TimeProvider
    {
        private Func<bool>? _failWhen;
        internal InvalidOperationException Failure { get; } = new("deadline registration failed");
        internal ServerCallCancellationLease Published { get; private set; }

        internal void FailAfterPublication(StripedLongMap<ServerCallCancellationState> calls,
            ServerCallCancellationState? replacement = null)
        {
            var thread = Environment.CurrentManagedThreadId;
            _failWhen = () =>
            {
                if (thread != Environment.CurrentManagedThreadId || !calls.TryGetValue(1, out var state))
                    return false;
                Published = state.CaptureLease(1);
                if (replacement is not null)
                    calls.Set(1, replacement);
                return true;
            };
        }

        public override long GetTimestamp()
        {
            if (_failWhen?.Invoke() != true)
                return base.GetTimestamp();
            _failWhen = null;
            throw Failure;
        }
    }

    private sealed class TrackingRollbackStub(RpcMethodKind kind) : IRpcStub
    {
        public long InterfaceHash => 803;
        internal int Invocations { get; private set; }

        public bool TryPrepareMethod(long methodId, out RpcGeneratedPreparedMethod method)
        {
            var stream = kind == RpcMethodKind.ClientStreaming;
            method = methodId == 1
                ? new(new RpcMethodDescriptor(InterfaceHash, methodId, kind,
                    false, stream, false, null, ClientStreamCount: stream ? 1 : 0)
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
