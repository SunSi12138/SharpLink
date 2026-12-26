using System.IO.Pipelines;
using System.Linq;
using SharpLink.Server;

namespace SharpLink.UnitTests.Server;

public partial class SharpLinkServerInvocationTests
{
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
        harness.Server.EnableAdmissionControl(options => options.Global.UseConcurrency(1));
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
    public async Task OversizedMappedErrorReturnsAFaultedReceiptAndReleasesDispatch()
    {
        var output = new Pipe();
        using var logger = new CaptureLoggerFactory();
        var mapper = new OversizedErrorMapper();
        await using var harness = new ServerDispatchHarness(new SynchronouslyThrowingStub(), output.Writer, 4096,
            loggerFactory: logger, maxFramePayloadBytes: 1024, mapper: mapper);
        harness.Server.EnableAdmissionControl(options => options.Global.UseConcurrency(1));
        var program = harness.Server.CurrentAdmissionProgramForTests!;
        var send = harness.Session.SendRpcErrorWithBackpressureAsync(1, mapper.Error);
        Ensure(send.IsFaulted, "frame construction failure must be returned to the response owner");
        try
        {
            await send;
            throw new Exception("an oversized error must fail");
        }
        catch (SharpLinkException exception) when (exception.Code == SharpLinkErrorCode.ResourceExhausted)
        {
        }
        await harness.Dispatch(2, ProtocolV2FrameFlags.Cancellable).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Ensure(mapper.Calls == 1 && logger.ErrorEntries.Count(entry =>
                   entry.Exception is SharpLinkException { Code: SharpLinkErrorCode.ResourceExhausted }) == 1,
            "the mapped error must fault frame construction once and reach the dispatch observer");
        Ensure(harness.GlobalActiveCalls == 0 && harness.Connection.ActiveCalls == 0 &&
               harness.Connection.CallCancellations.Count == 0 && program.Controller.ActivePermits == 0 &&
               program.Controller.GlobalConcurrencyStateForTests!.ActiveCount == 0 &&
               program.ActiveUses == 0 && program.DuplicateReleaseAttempts == 0 &&
               harness.Connection.PreparedBindings.Snapshot().Users == 0,
            "the faulted response must release every call, binding and admission owner");
        await output.Reader.CompleteAsync();
    }

    private sealed class OversizedErrorMapper : IRpcExceptionMapper
    {
        internal int Calls { get; private set; }
        internal SharpLinkException Error { get; } = new(SharpLinkErrorCode.Internal, new string('x', 2048));

        public SharpLinkException Map(Exception exception, SharpLinkServerInvocationContext context)
        {
            Calls++;
            return Error;
        }
    }
}
