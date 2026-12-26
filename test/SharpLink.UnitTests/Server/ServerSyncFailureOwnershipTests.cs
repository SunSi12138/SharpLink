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
        harness.Server.EnableAdmissionControl(options => options.Global.UseConcurrency(1));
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
        var invocations = 0;
        var stub = new SynchronouslyRespondingStub(() =>
        {
            invocations++;
            return ValueTask.CompletedTask;
        }, hasResponsePayload: false);
        await using var harness = new ServerDispatchHarness(stub, output.Writer, 1024, loggerFactory: logger);
        harness.Server.EnableAdmissionControl(options => options.Global.UseConcurrency(1));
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
        Ensure(invocations == 0, "a cancelled reservation must never reach the handler");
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
}
