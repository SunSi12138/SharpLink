using System.Buffers.Binary;
using System.IO.Pipelines;
using System.Linq;
using SharpLink.Server;

namespace SharpLink.UnitTests.Server;

public partial class SharpLinkServerInvocationTests
{
    [Test]
    [Arguments((int)ProtocolV2FrameFlags.None, false)]
    [Arguments((int)ProtocolV2FrameFlags.Cancellable, false)]
    [Arguments((int)ProtocolV2FrameFlags.Cancellable, true)]
    [Arguments((int)ProtocolV2FrameFlags.Compressed, false)]
    [Arguments((int)ProtocolV2FrameFlags.Compressed, true)]
    public async Task OneWayContextFailureReleasesActiveDispatch(int frameFlags, bool queue)
    {
        var flags = (ProtocolV2FrameFlags)frameFlags;
        var output = new Pipe();
        var failure = new IOException("transport endpoint unavailable");
        var armed = false;
        var mapper = new ThrowingMapper();
        using var logs = new CaptureLoggerFactory();
        var stub = new AdmissionProbeStub(oneWay: true);
        stub.Holder.Complete();
        var provider = flags == ProtocolV2FrameFlags.Compressed ? new TerminalLoopCompressionProvider() : null;
        await using var harness = new ServerDispatchHarness(stub, output.Writer, 1024,
            loggerFactory: logs, mapper: mapper, compression: provider,
            interceptedEndpoint: () => armed ? throw failure : null);
        harness.Server.UpdateCallCapacity(1, 1).RequirePublished();
        var program = queue || provider is not null ? EnableQueuedOneWayAdmission(harness) : null;
        using var holder = queue ? program!.Controller.GlobalConcurrencyStateForTests!.AttemptAcquire(1) : null;
        var timeout = TimeSpan.FromSeconds(5);
        var payload = new byte[ProtocolV3Constants.RequestPrefixBytes + (provider is null ? 0 : sizeof(uint) + 1)];
        if (provider is not null)
            BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(ProtocolV3Constants.RequestPrefixBytes), 64);
        armed = true;
        try
        {
            var pending = harness.DispatchPreparedPayload(1, payload, flags | ProtocolV2FrameFlags.OneWay);
            if (queue)
            {
                Ensure(!pending.IsCompleted && program!.Controller.QueuedCalls == 1,
                    "the endpoint must fail after the queued grant");
                holder!.Dispose();
            }
            await pending.WaitAsync(timeout);
        }
        finally { armed = false; }

        Ensure(stub.Invocations == 0 && mapper.Calls == 0 && logs.OneWayFailure is null &&
               logs.ErrorEntries.Count(entry => ReferenceEquals(entry.Exception, failure)) == 1,
            "the observer must see the original setup failure once without service exception mapping");
        Ensure(harness.GlobalActiveCalls == 0 && harness.Connection.ActiveCalls == 0 &&
               harness.Connection.CallCancellations.Count == 0 && harness.Connection.PreparedBindings.Snapshot().Users == 0,
            "context failure must retire the active permit, tracked call and binding");
        if (program is not null)
        {
            EnsureFailedDispatchReleased(harness, logs, failure);
            Ensure(program.Controller.QueuedCalls == 0 && program.Controller.QueuedBytes == 0,
                "context failure must release queued admission accounting");
        }
        if (provider is not null)
            Ensure(provider.DecompressCount == 1 && provider.DecodedOwner is { } owner &&
                   harness.Session.RuntimeContext.Buffers.CountRetainedCopiesForTests(owner) == 1 &&
                   harness.Server.RetainedCompressedBytesForDiagnostics == 0 &&
                   harness.Server.ActiveDecodeCountForDiagnostics == 0 && harness.Server.DecodedBytesInFlightForDiagnostics == 0,
                "the decoded payload and byte permits must be returned exactly once");
        await harness.Dispatch(2, ProtocolV2FrameFlags.OneWay).AsTask().WaitAsync(timeout);
        Ensure(stub.Invocations == 1 && stub.Holder.Consumptions == 1 && harness.GlobalActiveCalls == 0,
            "the next OneWay call must reuse the only dispatch slot on the same connection");
        await harness.Session.FlushSendQueueAsync().AsTask().WaitAsync(timeout);
        Ensure(!output.Reader.TryRead(out _), "neither OneWay call may send an acknowledgement or error");
        await output.Reader.CompleteAsync();
    }

    [Test]
    public async Task DirectOneWayContextProtocolViolationStillClosesConnection()
    {
        var output = new Pipe();
        var failure = new SharpLinkException(SharpLinkErrorCode.ProtocolViolation, "endpoint protocol failure");
        var armed = false;
        var stub = new AdmissionProbeStub(oneWay: true);
        await using var harness = new ServerDispatchHarness(stub, output.Writer, 1024,
            interceptedEndpoint: () => armed ? throw failure : null);
        var writer = new ReservationWriter(fail: true);
        harness.Server.EnableAdmissionControl(options => options.UsePartition(_ =>
        {
            Ensure(harness.Connection.CallCancellations.TryGetValue(1, out var state), "expected a tracked request");
            state.AttachPayloadOwner(harness.Session.RuntimeContext.Buffers, writer);
            return "test";
        }, partition => partition.UseConcurrency(1))).RequirePublished();
        armed = true;
        try { await harness.Dispatch(1, ProtocolV2FrameFlags.OneWay).AsTask().WaitAsync(TimeSpan.FromSeconds(5)); }
        finally { armed = false; }

        Ensure(harness.Connection.LifecycleState == ServerConnectionLifecycleState.Closed && writer.Returns == 1 &&
               stub.Invocations == 0 && harness.Connection.CallCancellations.Count == 0 &&
               harness.GlobalActiveCalls == 0 && harness.Connection.ActiveCalls == 0,
            "a secondary cleanup failure must not hide the original direct protocol violation");
        await output.Reader.CompleteAsync();
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task OneWayContextFailureDrainsInputUntilPeerCompletion(bool queue, bool earlyCompletion)
    {
        var output = new Pipe();
        var failure = new IOException("transport endpoint unavailable");
        var armed = false;
        using var logs = new CaptureLoggerFactory();
        var stub = new AdmissionProbeStub(oneWay: true, hasInput: true);
        await using var harness = new ServerDispatchHarness(stub, output.Writer, 1024,
            loggerFactory: logs, interceptedEndpoint: () => armed ? throw failure : null);
        var program = EnableQueuedOneWayAdmission(harness);
        var streams = harness.Session.StreamManager;
        using var holder = queue ? program.Controller.GlobalConcurrencyStateForTests!.AttemptAcquire(1) : null;
        armed = true;
        try
        {
            var pending = harness.DispatchOneWayInput(1);
            if (queue)
            {
                Ensure(!pending.IsCompleted && program.Controller.QueuedCalls == 1 && streams.ActiveStreamCount == 1,
                    "the queued OneWay input must have a pre-admission route");
                await streams.DispatchChunkAsync(1, 1, new ReadOnlySequence<byte>(new byte[sizeof(int)]));
                Ensure(harness.Server.PreAdmissionStreamBytesForDiagnostics == sizeof(int),
                    "the queued input must retain the buffered chunk before dispatch");
                if (earlyCompletion)
                    streams.CompletePeerStream(1, 1, null);
                holder!.Dispose();
            }
            await pending.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally { armed = false; }

        EnsureFailedDispatchReleased(harness, logs, failure);
        Ensure(stub.Invocations == 0 && program.Kernel.WaitForQueueCleanupAsync().IsCompletedSuccessfully &&
               harness.Server.PreAdmissionStreamBytesForDiagnostics == 0,
            "context failure must release queued input and its buffered bytes");
        // A synchronous throw after cleanup would re-enter pre-transfer rejection
        // and install a second discard route for an already completed input.
        Ensure(streams.TryCompleteTerminalStream(1, 1, null) == !earlyCompletion &&
               !streams.TryCompleteTerminalStream(1, 1, null) && streams.ActiveStreamCount == 0,
            "the discard route must retire exactly once at peer completion");
        await output.Reader.CompleteAsync();
    }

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
        var stub = new AdmissionProbeStub(oneWay: true);
        stub.Holder.Complete();
        await using var harness = new ServerDispatchHarness(stub, output.Writer, 1024,
            loggerFactory: logs, compression: provider);
        var program = EnableQueuedOneWayAdmission(harness);
        var controller = program.Controller;
        var limiter = controller.GlobalConcurrencyStateForTests!;
        using var holder = queue ? limiter.AttemptAcquire(1) : null;
        var payload = new byte[ProtocolV3Constants.RequestPrefixBytes + sizeof(uint) + 1];
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(ProtocolV3Constants.RequestPrefixBytes), 64);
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
        Ensure(stub.Invocations == 1 && stub.Holder.Consumptions == 1 && harness.GlobalActiveCalls == 0,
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
        var stub = new AdmissionProbeStub(oneWay: true);
        await using var harness = new ServerDispatchHarness(stub, output.Writer, 1024, loggerFactory: logs);
        harness.Server.UpdateCallCapacity(1, 1).RequirePublished();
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
        await AssertMalformedOneWayClosesConnection(failCleanup: false);
        await AssertMalformedOneWayClosesConnection(failCleanup: true);
    }

    private static async Task AssertMalformedOneWayClosesConnection(bool failCleanup)
    {
        var output = new Pipe();
        var stub = new AdmissionProbeStub(oneWay: true);
        await using var harness = new ServerDispatchHarness(stub, output.Writer, 1024);
        var writer = new ReservationWriter(fail: true);
        if (failCleanup)
        {
            harness.Server.EnableAdmissionControl(options => options.UsePartition(_ =>
            {
                Ensure(harness.Connection.CallCancellations.TryGetValue(1, out var state),
                    "the admission selector must see the tracked request");
                state.AttachPayloadOwner(harness.Session.RuntimeContext.Buffers, writer);
                return "test";
            }, partition => partition.UseConcurrency(1))).RequirePublished();
        }
        // The fixture supplies only the routing prefix, without the original length.
        await harness.Dispatch(1, ProtocolV2FrameFlags.OneWay | ProtocolV2FrameFlags.Compressed)
            .AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        if (failCleanup)
        {
            var program = harness.Server.CurrentAdmissionProgramForTests!;
            Ensure(writer.Returns == 1 && program.ActiveUses == 0 && program.Controller.ActivePermits == 0,
                "a secondary writer failure must not mask the original protocol violation");
        }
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
        var stub = new AdmissionProbeStub(oneWay: true, hasInput: selectorFails);
        await using var harness = new ServerDispatchHarness(stub, output.Writer, 1024, loggerFactory: logs);
        harness.Server.EnableAdmissionControl(options =>
        {
            if (selectorFails)
                options.UsePartition(_ => throw selectorFailure, rule => rule.UseConcurrency(1));
            else
                options.Global.UseConcurrency(1);
        }).RequirePublished();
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

    private static AdmissionProgram EnableQueuedOneWayAdmission(ServerDispatchHarness harness)
    {
        harness.Server.EnableAdmissionControl(options =>
        {
            options.Global.UseConcurrency(1);
            options.QueueOneWayCalls = true;
            options.MaxQueuedCalls = 1;
            options.MaxQueuedBytes = 1024;
            options.MaxQueueDelay = TimeSpan.FromSeconds(30);
        }).RequirePublished();
        return harness.Server.CurrentAdmissionProgramForTests!;
    }
}
