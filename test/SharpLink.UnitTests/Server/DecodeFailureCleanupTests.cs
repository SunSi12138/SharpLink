using System.Buffers.Binary;
using System.IO.Pipelines;
using System.Reflection;
using SharpLink.Server;

namespace SharpLink.UnitTests.Server;

public partial class SharpLinkServerInvocationTests
{
    [Test]
    [Arguments(false, false, SharpLinkErrorCode.DataLoss)]
    [Arguments(true, false, SharpLinkErrorCode.Internal)]
    [Arguments(false, false, SharpLinkErrorCode.Cancelled)]
    [Arguments(true, false, SharpLinkErrorCode.Cancelled)]
    [Arguments(false, true, SharpLinkErrorCode.DataLoss)]
    [Arguments(true, true, SharpLinkErrorCode.Cancelled)]
    [Arguments(false, true, SharpLinkErrorCode.ResourceExhausted)]
    [Arguments(true, false, SharpLinkErrorCode.ResourceExhausted)]
    [Arguments(true, false, SharpLinkErrorCode.ProtocolViolation)]
    [Arguments(false, true, SharpLinkErrorCode.ProtocolViolation)]
    public async Task DecodeFailureAndThrowingInputReleaseEveryOwner(
        bool queued, bool persistent, SharpLinkErrorCode expected)
    {
        var output = new Pipe();
        using var logs = new CaptureLoggerFactory();
        var stub = new AdmissionProbeStub(oneWay: false);
        var provider = new TerminalLoopCompressionProvider { FailDecode = true };
        await using var harness = new ServerDispatchHarness(stub, output.Writer, 1024,
            loggerFactory: logs, compression: provider,
            negotiatedMaxFramePayloadBytes: expected == SharpLinkErrorCode.ProtocolViolation ? 1024 : null);
        var server = harness.Server;
        if (persistent)
            typeof(SharpLinkServer).GetMethod("StartDecodeExecutor", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(server, null);
        server.EnableAdmissionControl(options =>
        {
            options.Global.UseConcurrency(1);
            options.MaxQueuedCalls = 1;
            options.MaxQueuedBytes = 1024;
            options.MaxQueueDelay = TimeSpan.FromSeconds(30);
        }).RequirePublished();
        var controller = server.CurrentAdmissionProgramForTests!.Controller;
        using var holder = queued ? controller.GlobalConcurrencyStateForTests!.AttemptAcquire(1) : null;
        var dispatcher = new ThrowOnExpirationDispatcher();
        harness.Session.StreamManager.Register(1, 1, dispatcher);
        var writer = new ReservationWriter(fail: true);
        var providerFailure = new InvalidOperationException("decode failed");
        if (expected is SharpLinkErrorCode.Cancelled or SharpLinkErrorCode.Internal)
        {
            provider.BeforeOutput = () =>
            {
                Ensure(harness.Connection.CallCancellations.TryGetValue(1, out var call),
                    "the decoder must run with a tracked call");
                if (expected == SharpLinkErrorCode.Cancelled)
                {
                    Ensure(call.TryCancel(ServerCallCancellationReason.RemoteCancel), "cancellation must win");
                    call.InvocationToken.ThrowIfCancellationRequested();
                }
                call.AttachPayloadOwner(harness.Session.RuntimeContext.Buffers, writer);
                throw providerFailure;
            };
        }

        var timeout = TimeSpan.FromSeconds(5);
        const ProtocolV2FrameFlags flags = ProtocolV2FrameFlags.Compressed | ProtocolV2FrameFlags.Cancellable;
        var payload = new byte[ProtocolV3Constants.RequestPrefixBytes + sizeof(uint) + 1];
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(ProtocolV3Constants.RequestPrefixBytes),
            persistent ? 1024 * 1024u : 2048u);
        using (var budget = expected == SharpLinkErrorCode.ResourceExhausted ? HoldDecodedBudget(harness) : null)
        {
            var pending = harness.DispatchPreparedPayload(1, payload, flags);
            if (queued)
            {
                Ensure(!pending.IsCompleted && controller.QueuedCalls == 1 &&
                       server.RetainedCompressedBytesForDiagnostics == payload.Length,
                    "a queued grant must retain the encoded payload before decode");
                holder!.Dispose();
            }
            await pending.WaitAsync(timeout);
        }

        Ensure(logs.ErrorEntries is [{ EventId.Id: LogEvents.Rpc.DispatchFailed }],
            "the request observer must receive one dispatch failure");
        var reported = logs.ErrorEntries[0].Exception;
        var failure = reported;
        if (expected == SharpLinkErrorCode.ProtocolViolation)
        {
            Ensure(reported is SharpLinkProtocolViolationException violation &&
                   dispatcher.Error is SharpLinkException original &&
                   violation.Reason == SharpLinkProtocolViolationException.Classify(original),
                "a secondary cleanup error must not change the protocol classification");
            failure = reported!.InnerException;
        }
        Ensure(failure is AggregateException { InnerExceptions: [var first, var second, ..] } &&
               ReferenceEquals(first, dispatcher.Error) && ReferenceEquals(second, dispatcher.Failure) &&
               dispatcher.Completions == 1 && harness.Session.StreamManager.ActiveStreamCount == 0,
            "the stream must see the original decoder failure once and its own error must follow it");
        if (expected == SharpLinkErrorCode.Cancelled)
            Ensure(dispatcher.Error is OperationCanceledException { CancellationToken.IsCancellationRequested: true },
                "a cancelled provider must preserve the invocation cancellation");
        else
            Ensure(dispatcher.Error is SharpLinkException error && error.Code == expected,
                "stream completion must retain the decoder's error classification");
        if (expected == SharpLinkErrorCode.Internal)
            Ensure(ReferenceEquals(dispatcher.Error!.InnerException, providerFailure) && writer.Returns == 1 &&
                   failure is AggregateException { InnerExceptions: [_, _, var third] } &&
                   ReferenceEquals(third, writer.Failure), "a failing call owner must be reported last and returned once");
        else
            Ensure(failure is AggregateException { InnerExceptions.Count: 2 }, "cleanup failures must not be repeated");

        Ensure(server.DecodeStartedWorkCountForDiagnostics == (persistent ? 1 : 0) &&
               server.DecodeQueueReservationsForDiagnostics == 0 && server.DecodeQueueDepthForDiagnostics == 0 &&
               controller.QueuedCalls == 0 && controller.QueuedBytes == 0 && stub.Invocations == 0 &&
               server.ActiveDecodeCountForDiagnostics == 0 && server.DecodedBytesInFlightForDiagnostics == 0 &&
               server.RetainedCompressedBytesForDiagnostics == 0,
            "all queue, decode and retained charges must be returned without entering the service");
        if (expected is SharpLinkErrorCode.ResourceExhausted or SharpLinkErrorCode.ProtocolViolation)
            Ensure(provider.DecompressCount == 0, "byte limits must be enforced before calling the provider");
        else
            Ensure(provider.DecompressCount == 1 && provider.DecodedOwner is { } owner &&
                   harness.Session.RuntimeContext.Buffers.CountRetainedCopiesForTests(owner) == 1,
                "the decoder's writer must return to its original pool");
        EnsureFailedDispatchReleased(harness, logs, reported!);
        await harness.Session.FlushSendQueueAsync().AsTask().WaitAsync(timeout);
        Ensure(!output.Reader.TryRead(out _), "a failed stream completion must not send an error response");
        await output.Reader.CompleteAsync();
    }

    private static IDisposable HoldDecodedBudget(ServerDispatchHarness harness)
    {
        Ensure(harness.Server.TryReserveCall(harness.Connection, out var permit) == ServerCallAdmissionResult.Acquired,
            "an independent call must hold the decoded byte budget");
        Ensure(permit!.TryAcquireDecodePermit(0, out var decode) &&
               decode!.TryReserveDecodedBytes(SharpLinkFlowControlOptions.DefaultMaxDecodedBytesInFlightPerServer),
            "the independent call must own all decoded bytes");
        return permit!;
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DecodeFailureSendsOriginalErrorAfterSuccessfulInputCompletion(bool cancelled)
    {
        var output = new Pipe();
        var provider = new TerminalLoopCompressionProvider { FailDecode = true };
        var stub = new AdmissionProbeStub(oneWay: false);
        await using var harness = new ServerDispatchHarness(stub, output.Writer, 1024, compression: provider);
        if (cancelled)
        {
            provider.BeforeOutput = () =>
            {
                Ensure(harness.Connection.CallCancellations.TryGetValue(1, out var call) &&
                       call.TryCancel(ServerCallCancellationReason.DeadlineExceeded), "the deadline must win");
                call.InvocationToken.ThrowIfCancellationRequested();
            };
        }
        harness.Session.StreamManager.Register(1, 1, new TerminalLoopRecordingDispatcher());
        var payload = new byte[ProtocolV3Constants.RequestPrefixBytes + sizeof(uint) + 1];
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(ProtocolV3Constants.RequestPrefixBytes), 64);
        var timeout = TimeSpan.FromSeconds(5);
        await harness.DispatchPreparedPayload(1, payload,
            ProtocolV2FrameFlags.Compressed | ProtocolV2FrameFlags.Cancellable).WaitAsync(timeout);
        var error = await ReadSingleDispatchErrorAsync(harness.Session, output.Reader, timeout);
        Ensure(error.Code == (cancelled ? SharpLinkErrorCode.DeadlineExceeded : SharpLinkErrorCode.DataLoss) &&
               stub.Invocations == 0 && harness.Session.StreamManager.ActiveStreamCount == 0 &&
               harness.GlobalActiveCalls == 0 && harness.Connection.CallCancellations.Count == 0 &&
               harness.Server.ActiveDecodeCountForDiagnostics == 0 && harness.Server.DecodedBytesInFlightForDiagnostics == 0,
            "successful input completion must preserve the provider error or the winning cancellation reason");
    }

    [Test]
    public async Task MalformedCompressedRequestStillClosesConnectionWhenInputCompletionThrows()
    {
        var output = new Pipe();
        var stub = new AdmissionProbeStub(oneWay: false);
        await using var harness = new ServerDispatchHarness(stub, output.Writer, 1024);
        var dispatcher = new ThrowOnExpirationDispatcher();
        harness.Session.StreamManager.Register(1, 1, dispatcher);
        // The fixture supplies the routing prefix without a compressed length.
        await harness.Dispatch(1, ProtocolV2FrameFlags.Compressed).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Ensure(dispatcher.Completions == 1 && dispatcher.Error is SharpLinkException { Code: SharpLinkErrorCode.ProtocolViolation } &&
               harness.Connection.LifecycleState == ServerConnectionLifecycleState.Closed && stub.Invocations == 0 &&
               harness.Connection.CallCancellations.Count == 0 && harness.Session.StreamManager.ActiveStreamCount == 0 &&
               harness.GlobalActiveCalls == 0 && harness.Connection.ActiveCalls == 0 &&
               harness.Server.ActiveDecodeCountForDiagnostics == 0,
            "the request loop must close the connection after releasing the malformed request");
        await output.Reader.CompleteAsync();
    }
}
