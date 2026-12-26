using System.Buffers.Binary;
using System.IO.Pipelines;
using System.Linq;
using SharpLink.Server;

namespace SharpLink.UnitTests.Server;

public partial class SharpLinkServerInvocationTests
{
    [Test]
    [Arguments(false, SharpLinkErrorCode.DataLoss)]
    [Arguments(false, SharpLinkErrorCode.Internal)]
    [Arguments(true, SharpLinkErrorCode.DataLoss)]
    [Arguments(true, SharpLinkErrorCode.Internal)]
    public async Task OneWayDecodeAndLoggerFailureReturnAllOwners(bool queue, SharpLinkErrorCode expected)
    {
        var output = new Pipe();
        var failure = new InvalidOperationException("decode logger failed");
        using var logs = new CaptureLoggerFactory { OneWayLogFailure = failure };
        var provider = new TerminalLoopCompressionProvider { FailDecode = true };
        if (expected == SharpLinkErrorCode.Internal)
            provider.BeforeOutput = () => throw new InvalidOperationException("provider failed");
        var stub = new OneWayRejectionStub();
        await using var harness = new ServerDispatchHarness(stub, output.Writer, 1024,
            loggerFactory: logs, compression: provider);
        var program = EnableQueuedOneWayAdmission(harness);
        var controller = program.Controller;
        var limiter = controller.GlobalConcurrencyStateForTests!;
        using var holder = queue ? limiter.AttemptAcquire(1) : null;
        var payload = new byte[ProtocolV2Constants.RequestPrefixBytes + sizeof(uint) + 1];
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(ProtocolV2Constants.RequestPrefixBytes), 64);
        const ProtocolV2FrameFlags flags = ProtocolV2FrameFlags.OneWay | ProtocolV2FrameFlags.Cancellable;
        var pending = harness.DispatchPreparedPayload(1, payload, flags | ProtocolV2FrameFlags.Compressed);
        if (queue)
        {
            Ensure(!pending.IsCompleted && controller.QueuedCalls == 1 && limiter.WaitingCount == 1 &&
                   harness.Server.RetainedCompressedBytesForDiagnostics > 0,
                "the compressed payload must wait for a grant before decoding");
            holder!.Dispose();
        }
        var timeout = TimeSpan.FromSeconds(5);
        await pending.WaitAsync(timeout);
        Ensure(provider.DecompressCount == 1 && stub.Invocations == 0 &&
               logs.OneWayFailure is SharpLinkException error && error.Code == expected &&
               logs.ErrorEntries.Count(entry => ReferenceEquals(entry.Exception, failure)) == 1,
            "the observer must see the logging failure once after a real decoder rejection");
        Ensure(harness.Server.RetainedCompressedBytesForDiagnostics == 0 &&
               harness.Server.ActiveDecodeCountForDiagnostics == 0 && harness.Server.DecodedBytesInFlightForDiagnostics == 0 &&
               harness.GlobalActiveCalls == 0 && harness.Connection.ActiveCalls == 0 &&
               harness.Connection.CallCancellations.Count == 0 && harness.Connection.PreparedBindings.Snapshot().Users == 0 &&
               controller.ActivePermits == 0 && controller.QueuedCalls == 0 && controller.QueuedBytes == 0 &&
               limiter.ActiveCount == 0 && program.ActiveUses == 0 && program.DuplicateReleaseAttempts == 0,
            "decoder rejection must release the permit, payload, call, binding and admission grant");
        await harness.Dispatch(2, flags).AsTask().WaitAsync(timeout);
        Ensure(stub.Invocations == 1 && harness.GlobalActiveCalls == 0,
            "the same connection must dispatch another call after the failed decoder");
        await output.Reader.CompleteAsync();
    }

    [Test]
    [NotInParallel]
    public async Task QueuedOneWayCapacityLoggerCannotRetireReenteredGeneration()
    {
        var output = new Pipe();
        var failure = new InvalidOperationException("capacity logger failed");
        var rentals = new List<ServerCallCancellationState>();
        ServerCallCancellationState? original = null;
        ServerCallCancellationLease replacement = default;
        using var logs = new CaptureLoggerFactory
        {
            OnResourceExhausted = () =>
            {
                // The queue may resume on a different, already full pool shard.
                // Keep intervening rentals live until we reach the returned state.
                for (var i = 0; i < 4096; i++)
                {
                    var next = ServerCallCancellationState.Rent(2, default, TimeProvider.System,
                        default, default, supportsCooperativeCancellation: false);
                    rentals.Add(next);
                    if (ReferenceEquals(next, original))
                    {
                        replacement = next.CaptureLease(2);
                        break;
                    }
                }
                throw failure;
            }
        };
        var stub = new OneWayRejectionStub();
        await using var harness = new ServerDispatchHarness(stub, output.Writer, 1024, loggerFactory: logs);
        harness.Server.UpdateCallCapacity(1, 1);
        var program = EnableQueuedOneWayAdmission(harness);
        var controller = program.Controller;
        var limiter = controller.GlobalConcurrencyStateForTests!;
        using var holder = limiter.AttemptAcquire(1);
        Ensure(harness.Server.TryReserveCall(harness.Connection, out var permit) == ServerCallAdmissionResult.Acquired,
            "the independent physical call must hold the only dispatch slot");
        try
        {
            var pending = harness.Dispatch(1, ProtocolV2FrameFlags.OneWay);
            Ensure(!pending.IsCompleted && controller.QueuedCalls == 1 &&
                   harness.Connection.CallCancellations.TryGetValue(1, out original),
                "the first request must wait for logical admission with a tracked state");
            var stale = original!.CaptureLease(1);
            holder.Dispose();
            await pending.AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Ensure(logs.ErrorEntries.Count(entry => ReferenceEquals(entry.Exception, failure)) == 1 &&
                   replacement.RequestId == 2 && !stale.TryAcquire() && replacement.TryAcquire(),
                "the faulted dispatch receipt must leave the reentrant rental alive");
            replacement.ReleaseUse();
            Ensure(stub.Invocations == 0 && harness.GlobalActiveCalls == 1 && harness.Connection.ActiveCalls == 1 &&
                   harness.Connection.CallCancellations.Count == 0 && harness.Connection.PreparedBindings.Snapshot().Users == 0 &&
                   controller.ActivePermits == 0 && controller.QueuedCalls == 0 && controller.QueuedBytes == 0 &&
                   limiter.ActiveCount == 0 && program.ActiveUses == 0 && program.DuplicateReleaseAttempts == 0,
                "the rejected request must release its own owners and leave the capacity holder intact");
        }
        finally
        {
            permit!.Dispose();
            foreach (var rental in rentals)
                rental.Dispose();
        }
        await output.Reader.CompleteAsync();
    }

    [Test]
    public async Task ImmediateOneWayMalformedCompressedEnvelopeStillClosesConnection()
    {
        var output = new Pipe();
        var stub = new OneWayRejectionStub();
        await using var harness = new ServerDispatchHarness(stub, output.Writer, 1024);
        var writer = new ReservationWriter(fail: true);
        harness.Server.EnableAdmissionControl(options => options.UsePartition(_ =>
        {
            Ensure(harness.Connection.CallCancellations.TryGetValue(1, out var state),
                "the admission selector must see the tracked request");
            state.AttachPayloadOwner(harness.Session.RuntimeContext.Buffers, writer);
            return "test";
        }, partition => partition.UseConcurrency(1)));
        var program = harness.Server.CurrentAdmissionProgramForTests!;
        // The fixture supplies only the routing prefix, without the original length.
        await harness.Dispatch(1, ProtocolV2FrameFlags.OneWay | ProtocolV2FrameFlags.Compressed)
            .AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Ensure(writer.Returns == 1 && program.ActiveUses == 0 && program.Controller.ActivePermits == 0,
            "a secondary writer failure must not mask the original protocol violation");
        Ensure(harness.Connection.LifecycleState == ServerConnectionLifecycleState.Closed &&
               harness.Connection.CallCancellations.Count == 0 && harness.GlobalActiveCalls == 0 &&
               harness.Connection.ActiveCalls == 0 && harness.Server.ActiveDecodeCountForDiagnostics == 0 &&
               stub.Invocations == 0,
            "the synchronous protocol violation must reach the connection-close boundary after cleanup");
        await output.Reader.CompleteAsync();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task SynchronousOneWayServiceAndLoggerFailureRetireAllOwners(bool queue)
    {
        var output = new Pipe();
        var failure = new InvalidOperationException("service logger failed");
        using var logs = new CaptureLoggerFactory { OneWayLogFailure = failure };
        var stub = new OneWayRejectionStub(failFirst: true);
        await using var harness = new ServerDispatchHarness(stub, output.Writer, 1024, loggerFactory: logs);
        var program = EnableQueuedOneWayAdmission(harness);
        var controller = program.Controller;
        var limiter = controller.GlobalConcurrencyStateForTests!;
        using var holder = queue ? limiter.AttemptAcquire(1) : null;
        const ProtocolV2FrameFlags flags = ProtocolV2FrameFlags.OneWay | ProtocolV2FrameFlags.Cancellable;
        var pending = harness.Dispatch(1, flags);
        if (queue)
        {
            Ensure(!pending.IsCompleted && controller.QueuedCalls == 1 && limiter.WaitingCount == 1,
                "the queued request must wait for a real admission grant");
            holder!.Dispose();
        }
        var timeout = TimeSpan.FromSeconds(5);
        await pending.AsTask().WaitAsync(timeout);
        Ensure(stub.Invocations == 1 && logs.ErrorEntries.Count(entry => ReferenceEquals(entry.Exception, failure)) == 1 &&
               harness.GlobalActiveCalls == 0 && harness.Connection.ActiveCalls == 0 &&
               harness.Connection.CallCancellations.Count == 0 && harness.Connection.PreparedBindings.Snapshot().Users == 0 &&
               controller.ActivePermits == 0 && controller.QueuedCalls == 0 && controller.QueuedBytes == 0 &&
               limiter.ActiveCount == 0 && program.ActiveUses == 0 && program.DuplicateReleaseAttempts == 0,
            "a synchronous service failure must release all owners even when its logger throws");
        await harness.Dispatch(2, flags).AsTask().WaitAsync(timeout);
        Ensure(stub.Invocations == 2 && harness.GlobalActiveCalls == 0 && program.ActiveUses == 0,
            "the next request must still dispatch");
        await output.Reader.CompleteAsync();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task OneWayAdmissionLoggerFailureReleasesTrackedRequest(bool selectorFails)
    {
        var output = new Pipe();
        var selectorFailure = new InvalidOperationException("partition selection failed");
        var failure = new InvalidOperationException("admission logger failed");
        using var logs = new CaptureLoggerFactory
        {
            OneWayLogFailure = failure,
            OnResourceExhausted = () => throw failure
        };
        var stub = new OneWayRejectionStub(hasInput: selectorFails);
        await using var harness = new ServerDispatchHarness(stub, output.Writer, 1024, loggerFactory: logs);
        harness.Server.EnableAdmissionControl(options =>
        {
            if (selectorFails)
                options.UsePartition(_ => throw selectorFailure, rule => rule.UseConcurrency(1));
            else
                options.Global.UseConcurrency(1);
        });
        var program = harness.Server.CurrentAdmissionProgramForTests!;
        using var holder = selectorFails ? null : program.Controller.GlobalConcurrencyStateForTests!.AttemptAcquire(1);
        var pending = selectorFails
            ? harness.DispatchOneWayInput(1)
            : harness.Dispatch(1, ProtocolV2FrameFlags.OneWay).AsTask();
        await pending.WaitAsync(TimeSpan.FromSeconds(5));
        if (selectorFails)
        {
            var streams = harness.Session.StreamManager;
            Ensure(streams.TryCompleteTerminalStream(1, 1, null) && !streams.TryCompleteTerminalStream(1, 1, null),
                "a rejected OneWay input must keep its discard route through a logging failure until the peer completes");
        }
        Ensure(ReferenceEquals(logs.OneWayFailure, selectorFails ? selectorFailure : null) &&
               logs.ErrorEntries.Count(entry => ReferenceEquals(entry.Exception, failure)) == 1 &&
               stub.Invocations == 0 && harness.Connection.CallCancellations.Count == 0 &&
               harness.Connection.PreparedBindings.Snapshot().Users == 0 && program.Controller.ActivePermits == 0 &&
               program.ActiveUses == 0 && program.DuplicateReleaseAttempts == 0,
            "an admission rejection must retire the tracked call even if logging fails");
        await output.Reader.CompleteAsync();
    }

    private sealed class OneWayRejectionStub(bool failFirst = false, bool hasInput = false) : IRpcStub
    {
        public long InterfaceHash => 802;
        internal int Invocations { get; private set; }

        public bool TryPrepareMethod(long methodId, out RpcGeneratedPreparedMethod method)
        {
            method = methodId == 1
                ? new(new RpcMethodDescriptor(InterfaceHash, methodId, RpcMethodKind.OneWay,
                    false, hasInput, false, null, ClientStreamCount: hasInput ? 1 : 0)
                { SupportsCancellation = true }, Execute)
                : default;
            return methodId == 1;
        }

        private ValueTask Execute(object service, IRpcGeneratedServerBridge bridge, in RpcMethodDescriptor method,
            long requestId, ReadOnlySequence<byte> args, IBufferWriter<byte>? output,
            CancellationToken cancellationToken, in RpcGeneratedEntryDeadline entryDeadline)
        {
            if (++Invocations == 1 && failFirst)
                throw new InvalidOperationException("synchronous service failure");
            return ValueTask.CompletedTask;
        }
    }

    private static AdmissionProgram EnableQueuedOneWayAdmission(ServerDispatchHarness harness)
    {
        harness.Server.EnableAdmissionControl(options =>
        {
            options.Global.UseConcurrency(1);
            options.QueueOneWayCalls = true;
            options.MaxQueuedCalls = 1;
            options.MaxQueuedBytes = 1024;
            options.MaxQueueDelay = TimeSpan.FromSeconds(30);
        });
        return harness.Server.CurrentAdmissionProgramForTests!;
    }

    private sealed class ReservationWriter(bool fail) : IRpcByteBufferWriter
    {
        internal Exception Failure { get; } = new InvalidOperationException("reservation writer failed");
        internal int Returns { get; private set; }
        public int WrittenCount => 0;
        public ReadOnlyMemory<byte> WrittenMemory => default;
        public Span<byte> WrittenSpan => default;
        public int Capacity => 0;
        public void Advance(int count) => throw new NotSupportedException();
        public Memory<byte> GetMemory(int sizeHint = 0) => throw new NotSupportedException();
        public Span<byte> GetSpan(int sizeHint = 0) => throw new NotSupportedException();
        public void Clear() => throw new NotSupportedException();

        public void Dispose()
        {
            Returns++;
            if (fail)
                throw Failure;
        }
    }
}
