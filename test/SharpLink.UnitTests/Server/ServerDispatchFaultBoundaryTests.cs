using System.IO.Pipelines;
using System.Linq;
using SharpLink.Server;

namespace SharpLink.UnitTests.Server;

public partial class SharpLinkServerInvocationTests
{
    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task SyncInvocationFailureReleasesOwnersWhenLoggingThrows(bool hasReturn, bool remoteCancel)
    {
        var output = new Pipe();
        var mapper = new ThrowingMapper();
        var logFailure = new InvalidOperationException("terminal log failed");
        using var logger = new CaptureLoggerFactory
        {
            OnLog = (id, exception) =>
            {
                if (id == LogEvents.Rpc.CallAbandoned || ReferenceEquals(exception, mapper.Failure))
                    throw logFailure;
            }
        };
        var source = new PayloadCompletionSource();
        if (!remoteCancel)
            source.Fail(new InvalidOperationException("completed service failure"));
        StripedLongMap<ServerCallCancellationState>? calls = null;
        var stub = new SynchronouslyRespondingStub(() =>
        {
            if (!remoteCancel)
                return source.Task;
            Ensure(calls!.TryGetValue(1, out var state) && state.TryCancel(ServerCallCancellationReason.RemoteCancel),
                "remote cancellation must win while the handler owns the request");
            throw new OperationCanceledException();
        }, hasResponsePayload: hasReturn);
        await using var harness = new ServerDispatchHarness(stub, output.Writer, 1024, loggerFactory: logger, mapper: mapper);
        calls = harness.Connection.CallCancellations;
        harness.Server.EnableAdmissionControl(options => options.Global.UseConcurrency(1)).RequirePublished();
        var flags = ProtocolV2FrameFlags.Cancellable;
        if (hasReturn)
            flags |= ProtocolV2FrameFlags.HasReturn;
        await harness.Dispatch(1, flags).AsTask().WaitAsync(TimeSpan.FromSeconds(5));

        Ensure(source.Consumptions == (remoteCancel ? 0 : 1) && mapper.Calls == (remoteCancel ? 0 : 1),
            "a claimed error consumes and maps its source once, a cancelled call does neither");
        EnsureFailedDispatchReleased(harness, logger, logFailure);
        await harness.Session.FlushSendQueueAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Ensure(!output.Reader.TryRead(out _), "failed terminal callbacks must not initiate an extra response");
        await output.Reader.CompleteAsync();
    }

    [Test]
    [NotInParallel]
    public async Task CancellationBeforeActivationReleasesReservedOwnersWhenLoggingThrows()
    {
        var output = new Pipe();
        var logFailure = new InvalidOperationException("abandonment log failed");
        using var logger = new CaptureLoggerFactory
        {
            OnLog = (id, _) =>
            {
                if (id == LogEvents.Rpc.CallAbandoned)
                    throw logFailure;
            }
        };
        var stub = new AdmissionProbeStub(oneWay: false);
        stub.Holder.Complete();
        await using var harness = new ServerDispatchHarness(stub, output.Writer, 1024, loggerFactory: logger);
        harness.Server.EnableAdmissionControl(options => options.Global.UseConcurrency(1)).RequirePublished();
        try
        {
            ServerCallCancellationState.BeforeRequestActivationForTests = state =>
                Ensure(state.TryCancel(ServerCallCancellationReason.RemoteCancel), "cancellation must win activation");
            await harness.Dispatch(1, ProtocolV2FrameFlags.Cancellable).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            ServerCallCancellationState.BeforeRequestActivationForTests = null;
        }
        Ensure(stub.Invocations == 0, "a cancelled reservation must never reach the handler");
        EnsureFailedDispatchReleased(harness, logger, logFailure);
        await output.Reader.CompleteAsync();
    }

    private static void EnsureFailedDispatchReleased(
        ServerDispatchHarness harness, CaptureLoggerFactory logger, Exception failure)
    {
        var program = harness.Server.CurrentAdmissionProgramForTests!;
        Ensure(harness.GlobalActiveCalls == 0 && harness.Connection.ActiveCalls == 0 &&
               harness.Connection.CallCancellations.Count == 0 && program.Controller.ActivePermits == 0 &&
               program.Controller.GlobalConcurrencyStateForTests!.ActiveCount == 0 &&
               program.ActiveUses == 0 && program.DuplicateReleaseAttempts == 0 &&
               harness.Connection.PreparedBindings.Snapshot().Users == 0,
            "terminal failures must release the call, binding and admission owners once");
        Ensure(logger.ErrorEntries.Count(entry => ReferenceEquals(entry.Exception, failure)) == 1,
            "the dispatch observer must receive the original logger failure once");
    }

    [Test]
    [Arguments(true, true)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(false, false)]
    public async Task ContextSetupFailureReturnsTheResponseAndReleasesTheDispatch(bool payload, bool admission)
    {
        var output = new Pipe();
        var failure = new IOException("failed to read the transport endpoint");
        using var logger = new CaptureLoggerFactory();
        var armed = false;
        var entered = 0;
        var stub = new SynchronouslyRespondingStub(() =>
        {
            entered++;
            return ValueTask.CompletedTask;
        }, hasResponsePayload: payload);
        await using var harness = new ServerDispatchHarness(stub, output.Writer, 1024,
            loggerFactory: logger, interceptedEndpoint: () => armed ? throw failure : null);
        if (admission)
            harness.Server.EnableAdmissionControl(options => options.Global.UseConcurrency(1)).RequirePublished();
        var flags = ProtocolV2FrameFlags.Cancellable;
        if (payload)
            flags |= ProtocolV2FrameFlags.HasReturn;

        var pool = harness.Session.RuntimeContext.Buffers;
        var writer = harness.Session.RentFrameWriter();
        pool.Return(writer);
        armed = true;
        try { await harness.Dispatch(145, flags).AsTask().WaitAsync(TimeSpan.FromSeconds(5)); }
        finally { armed = false; }

        Ensure(entered == 0 && logger.ErrorEntries.Count(x => ReferenceEquals(x.Exception, failure)) == 1,
            "a failed context must reach the dispatch observer once without entering user code");
        Ensure(pool.CountRetainedCopiesForTests(writer) == 1, "the original response writer must be returned once");
        Ensure(harness.GlobalActiveCalls == 0 && harness.Connection.ActiveCalls == 0 &&
               harness.Connection.CallCancellations.Count == 0 && harness.Connection.PreparedBindings.Snapshot().Users == 0,
            "context failure must release active calls, cancellation and the binding");
        if (admission)
            EnsureFailedDispatchReleased(harness, logger, failure);
        Ensure(!output.Reader.TryRead(out _), "context setup failure must not generate a service response");
        await output.Reader.CompleteAsync();
    }

    private sealed class EndpointProbeTransport(ITransportConnection transport, Func<System.Net.EndPoint?> read)
        : ITransportConnection
    {
        public string Id => transport.Id;
        public PipeReader Input => transport.Input;
        public PipeWriter Output => transport.Output;
        public System.Net.EndPoint? LocalEndPoint => transport.LocalEndPoint;
        public System.Net.EndPoint? RemoteEndPoint => read();
        public ValueTask DisposeAsync() => transport.DisposeAsync();
    }

    private sealed class ThrowingMapper : IRpcExceptionMapper
    {
        internal int Calls { get; private set; }
        internal Exception Failure { get; } = new InvalidOperationException("mapper failed");

        public SharpLinkException Map(Exception exception, SharpLinkServerInvocationContext context)
        {
            Calls++;
            throw Failure;
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task BrokenRequestScopeAndLoggerCannotStopDetachedDispatch(bool failDispose)
    {
        var output = new Pipe();
        var failure = new InvalidOperationException("broken request scope");
        using var logger = new CaptureLoggerFactory
        {
            RequestScope = id => id != 1 ? null : failDispose ? new BrokenRequestScope(failure) : throw failure,
            ThrowOnError = true
        };
        var stub = new AdmissionProbeStub(oneWay: true);
        stub.Holder.Complete();
        await using var harness = new ServerDispatchHarness(stub, output.Writer, 1024, loggerFactory: logger);
        harness.Server.EnableAdmissionControl(options => options.Global.UseConcurrency(1)).RequirePublished();
        var program = harness.Server.CurrentAdmissionProgramForTests!;
        const ProtocolV2FrameFlags flags = ProtocolV2FrameFlags.OneWay | ProtocolV2FrameFlags.Cancellable;
        Ensure(harness.LaunchDetached(1, flags).IsCompletedSuccessfully &&
               logger.ErrorEntries.Count(entry => ReferenceEquals(entry.Exception, failure)) == 1,
            "the request fault must be observed even if the logger throws again");
        Ensure(harness.LaunchDetached(2, flags).IsCompletedSuccessfully &&
               stub.Invocations == (failDispose ? 2 : 1) && stub.Holder.Consumptions == 1 &&
               stub.Follower.Consumptions == (failDispose ? 1 : 0),
            "the next request must still dispatch on the same connection");
        Ensure(harness.GlobalActiveCalls == 0 && harness.Connection.ActiveCalls == 0 &&
               harness.Connection.CallCancellations.Count == 0 && program.Controller.ActivePermits == 0 &&
               program.ActiveUses == 0 && program.DuplicateReleaseAttempts == 0 &&
               harness.Connection.PreparedBindings.Snapshot().Users == 0,
            "scope faults must not leak or double-release the call");
        await output.Reader.CompleteAsync();
    }

    private sealed class BrokenRequestScope(Exception failure) : IDisposable
    {
        public void Dispose() => throw failure;
    }

    [Test]
    public async Task InvalidErrorCodeReturnsAFaultedReceipt()
    {
        var output = new Pipe();
        await using var harness = new ServerDispatchHarness(new SynchronouslyThrowingStub(), output.Writer, 4096);
        var send = harness.Session.SendRpcErrorWithBackpressureAsync(1, SharpLinkErrorCode.Unknown, 0, "invalid");
        Ensure(send.IsFaulted, "frame construction failure must be returned to the response owner");
        try
        {
            await send;
            throw new Exception("an undefined wire error code must fail");
        }
        catch (ArgumentOutOfRangeException)
        {
        }
        await output.Reader.CompleteAsync();
    }

    [Test]
    public async Task OversizedMappedErrorRepliesWithinNegotiatedFrameAndReleasesDispatch()
    {
        var output = new Pipe();
        using var logger = new CaptureLoggerFactory();
        var mapper = new OversizedErrorMapper();
        await using var harness = new ServerDispatchHarness(new SynchronouslyThrowingStub(), output.Writer, 4096,
            loggerFactory: logger, negotiatedMaxFramePayloadBytes: 1024, mapper: mapper);
        harness.Server.EnableAdmissionControl(options => options.Global.UseConcurrency(1)).RequirePublished();
        var program = harness.Server.CurrentAdmissionProgramForTests!;
        await harness.LaunchDetached(7, ProtocolV2FrameFlags.Cancellable).WaitAsync(TimeSpan.FromSeconds(5));
        Ensure(mapper.Calls == 1 && harness.Session.IsConnected &&
               !logger.ErrorEntries.Any(entry => entry.Exception is SharpLinkException
               { Code: SharpLinkErrorCode.ResourceExhausted }),
            "the mapped error must reach the caller without a local frame construction failure");
        Ensure(harness.GlobalActiveCalls == 0 && harness.Connection.ActiveCalls == 0 &&
               harness.Connection.CallCancellations.Count == 0 && program.Controller.ActivePermits == 0 &&
               program.Controller.GlobalConcurrencyStateForTests!.ActiveCount == 0 &&
               program.ActiveUses == 0 && program.DuplicateReleaseAttempts == 0 &&
               harness.Connection.PreparedBindings.Snapshot().Users == 0,
            "the truncated response must release every call, binding and admission owner");
        await CheckSingleErrorResponseAsync(harness, output.Reader,
            new(mapper.Error.Code, mapper.Error.DetailCode, new string('x', 1018), true));
    }

    private sealed class OversizedErrorMapper : IRpcExceptionMapper
    {
        internal int Calls { get; private set; }
        internal SharpLinkException Error { get; } = new(SharpLinkErrorCode.Internal, 0x7777, new string('x', 2048));

        public SharpLinkException Map(Exception exception, SharpLinkServerInvocationContext context)
        {
            Calls++;
            return Error;
        }
    }
}
