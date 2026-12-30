using System.Buffers.Binary;
using System.IO.Pipelines;
using System.Linq;
using SharpLink.Server;

namespace SharpLink.UnitTests.Server;

public partial class SharpLinkServerInvocationTests
{
    [Test]
    [Arguments(true, false)]
    [Arguments(true, true)]
    [Arguments(false, false)]
    [Arguments(false, true)]
    public async Task PendingInvocationPreservesServiceAndStreamFailures(bool hasReturn, bool cancelled)
    {
        var output = new Pipe();
        using var logger = new CaptureLoggerFactory();
        var source = new PayloadCompletionSource();
        var stub = new SynchronouslyRespondingStub(() => source.Task, hasResponsePayload: hasReturn);
        await using var harness = new ServerDispatchHarness(stub, output.Writer, 1024, loggerFactory: logger);
        harness.Server.EnableAdmissionControl(options => options.Global.UseConcurrency(1)).RequirePublished();
        var flags = ProtocolV2FrameFlags.Cancellable;
        if (hasReturn)
            flags |= ProtocolV2FrameFlags.HasReturn;
        var pool = harness.Session.RuntimeContext.Buffers;
        var writer = hasReturn ? harness.Session.RentFrameWriter() : null;
        if (writer is not null)
            pool.Return(writer);

        var pending = harness.Dispatch(1, flags);
        Ensure(!pending.IsCompleted && (writer is null || pool.CountRetainedCopiesForTests(writer) == 0),
            "dispatch must suspend with the original response writer checked out");
        var dispatcher = new ThrowOnExpirationDispatcher();
        harness.Session.StreamManager.Register(1, 1, dispatcher);
        Exception failure;
        if (cancelled)
        {
            Ensure(harness.Connection.CallCancellations.TryGetValue(1, out var call) &&
                   call.TryCancel(ServerCallCancellationReason.RemoteCancel) && call.InvocationToken.IsCancellationRequested,
                "remote cancellation must reach the suspended handler");
            failure = new OperationCanceledException(call!.InvocationToken);
        }
        else
            failure = new InvalidOperationException("handler failed");
        source.Fail(failure);
        await pending.AsTask().WaitAsync(TimeSpan.FromSeconds(5));

        var reported = logger.ErrorEntries.Single().Exception;
        Ensure(reported is AggregateException { InnerExceptions: [var first, var second] } &&
               ReferenceEquals(first, failure) && ReferenceEquals(second, dispatcher.Failure),
            "the observer must receive the handler failure followed by the stream cleanup failure");
        EnsureFailedDispatchReleased(harness, logger, reported!);
        Ensure(source.Consumptions == 1 && dispatcher.Completions == 1 && ReferenceEquals(dispatcher.Error, failure) &&
               harness.Session.StreamManager.ActiveStreamCount == 0 &&
               (writer is null || pool.CountRetainedCopiesForTests(writer) == 1),
            "dispatch must consume the invocation once, drain the input and return the original writer");
        await harness.Session.FlushSendQueueAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Ensure(!output.Reader.TryRead(out _), "failed stream cleanup must not publish a partial or second response");
        await output.Reader.CompleteAsync();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task FailedResponseWriterReturnIsNeverRetried(bool abandoned)
    {
        var output = new Pipe();
        await using var harness = new ServerDispatchHarness(new SynchronouslyRespondingStub(), output.Writer, 1024);
        var connection = harness.Connection;
        var calls = connection.CallCancellations;
        var admission = new ServerCallAdmission(harness.Server, 1, 1);
        Ensure(admission.TryReserveDispatchCall(connection, false, false, out var permit) ==
               ServerCallAdmissionResult.Acquired, "the response must own a real request permit");
        var state = ServerCallCancellationState.Rent(1, default, TimeProvider.System,
            default, default, supportsCooperativeCancellation: true);
        Ensure(state.TryActivateRequest(permit), "the pending call must own the active permit");
        calls.Set(1, state);

        // The pool ignores duplicate returns of a pooled writer. An external writer
        // exposes every return attempt, including a retry after Dispose throws.
        var writer = new ReservationWriter(fail: true);
        var payload = new ReservationWriter(fail: !abandoned);
        state.AttachPayloadOwner(harness.Session.RuntimeContext.Buffers, payload);
        var source = new PayloadCompletionSource();
        var response = harness.Server.CompleteReadyResponse(source.Task, connection, 1, writer, default,
            state, calls, null, null, default, state.InvocationToken, permit);
        Ensure(!response.IsCompleted && writer.Returns == 0, "the handler still owns its response");
        var failure = new InvalidOperationException("handler failed");
        var dispatcher = new ThrowOnExpirationDispatcher();
        if (abandoned)
        {
            Ensure(state.TryCancel(ServerCallCancellationReason.RemoteCancel), "cancellation must win the response");
            source.Complete();
        }
        else
        {
            harness.Session.StreamManager.Register(1, 1, dispatcher);
            source.Fail(failure);
        }

        Exception? reported = null;
        try { await response.AsTask().WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (Exception error) { reported = error; }
        if (abandoned)
            Ensure(ReferenceEquals(reported, writer.Failure), "abandonment must propagate the first return failure");
        else
            Ensure(reported is AggregateException aggregate &&
                   aggregate.InnerExceptions.SequenceEqual(
                       new[] { failure, dispatcher.Failure, writer.Failure, payload.Failure }),
                "each failure must be preserved once in occurrence order");
        Ensure(writer.Returns == 1 && payload.Returns == 1 && source.Consumptions == 1 && admission.ActiveCallCount == 0 &&
               connection.ActiveCalls == 0 && calls.Count == 0 && harness.Session.StreamManager.ActiveStreamCount == 0,
            "the response must return the writer exactly once and release the request even when cleanup fails");
        await output.Reader.CompleteAsync();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task QueuedInvocationPreservesFailuresAcrossBothPayloadReturns(bool hasReturn)
    {
        var output = new Pipe();
        var source = new PayloadCompletionSource();
        var stub = new SynchronouslyRespondingStub(() => source.Task, hasResponsePayload: hasReturn);
        await using var harness = new ServerDispatchHarness(stub, output.Writer, 1024);
        harness.Server.EnableAdmissionControl(options => options.Global.UseConcurrency(1)).RequirePublished();
        var program = harness.Server.CurrentAdmissionProgramForTests!;
        var context = new AdmissionRequestContext(harness.Method.ContractId, harness.Method.MethodId, harness.Method.Kind,
            "test", null, null);
        var decision = await program.Controller.AcquireAsync(context, ProtocolV3Constants.RequestPrefixBytes, false, default, default);
        // The harness installs its only method in the first slot of a fresh session.
        var route = RpcRouteId.Pack(1, 1);
        var preparation = harness.Connection.PreparedBindings.BorrowDispatch(route, out var binding);
        Ensure(preparation.IsBound && preparation.HasMethod, "the queued method must have a live route");
        var prefix = new byte[ProtocolV3Constants.RequestPrefixBytes];
        BinaryPrimitives.WriteUInt64LittleEndian(prefix, route.RawValue);
        var queued = new ReservationWriter(fail: true) { Payload = prefix };
        var payload = new ReservationWriter(fail: true);
        var calls = harness.Connection.CallCancellations;
        var state = ServerCallCancellationState.Rent(1, default, TimeProvider.System, default, default, true);
        Ensure(program.TryAcquireUse(), "the queued request must hold a program use");
        state.AttachAdmissionProgramUse(program);
        state.AttachPayloadOwner(harness.Session.RuntimeContext.Buffers, payload);
        calls.Set(1, state);
        var flags = ProtocolV2FrameFlags.Cancellable;
        if (hasReturn)
            flags |= ProtocolV2FrameFlags.HasReturn;
        var dispatcher = new ThrowOnExpirationDispatcher();
        using (binding)
        {
            var pending = harness.Server.AwaitRpcAdmissionAsync(ValueTask.FromResult(decision),
                new QueuedAdmissionPayload(queued), harness.Connection, 1, flags, calls, default,
                state, program, binding, preparation.Facts, preparation.ModuleCancellation);
            Ensure(!pending.IsCompleted && payload.Returns == 0 && queued.Returns == 0,
                "the suspended invocation must still own both payloads");
            harness.Session.StreamManager.Register(1, 1, dispatcher);
            Exception failure = new InvalidOperationException("handler failed");
            if (!hasReturn)
            {
                Ensure(state.TryCancel(ServerCallCancellationReason.RemoteCancel), "cancellation must reach the handler");
                failure = new OperationCanceledException(state.InvocationToken);
            }
            source.Fail(failure);
            try
            {
                await pending.AsTask().WaitAsync(TimeSpan.FromSeconds(5));
                throw new Exception("the queued observer must receive all dispatch failures");
            }
            catch (AggregateException aggregate)
            {
                Ensure(aggregate.InnerExceptions.SequenceEqual(
                        new[] { failure, dispatcher.Failure, payload.Failure, queued.Failure }),
                    "queued payload return must follow handler, stream and call-state cleanup errors");
            }
        }
        Ensure(source.Consumptions == 1 && dispatcher.Completions == 1 && payload.Returns == 1 && queued.Returns == 1 &&
               calls.Count == 0 && program.ActiveUses == 0 && program.DuplicateReleaseAttempts == 0 &&
               program.Controller.ActivePermits == 0 && harness.GlobalActiveCalls == 0 && harness.Connection.ActiveCalls == 0 &&
               harness.Session.StreamManager.ActiveStreamCount == 0 && harness.Connection.PreparedBindings.Snapshot().Users == 0,
            "the queued dispatch must consume its receipt and retire each owner exactly once");
        await output.Reader.CompleteAsync();
    }
}
