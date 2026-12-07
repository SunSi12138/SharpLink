using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SharpLink.Server;
using SharpLink.UnitTests.Runtime;
using System.Buffers.Binary;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.IO.Pipelines;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using System.Threading.Tasks.Sources;

namespace SharpLink.UnitTests.Server;

public partial class SharpLinkServerInvocationTests
{
    [Test]
    public async Task FailedInvocationShouldPreserveLeaseCleanupFailure()
    {
        await VerifyFailedLeasedInvocation(synchronousThrow: false, sourceThrowsOnConsume: false);
        await VerifyFailedLeasedInvocation(synchronousThrow: true, sourceThrowsOnConsume: false);
        await VerifyFailedLeasedInvocation(synchronousThrow: false, sourceThrowsOnConsume: true);
    }

    private static async Task VerifyFailedLeasedInvocation(bool synchronousThrow, bool sourceThrowsOnConsume)
    {
        await using var server = SharpLinkServerBuilder.Create().UseGeneratedManifestSource(FixedGeneratedManifestSource.Empty)
            .DisableAutomaticServiceRegistration()
            .UseTransport(new IdleListener())
            .Build();
        await using var session = new RpcSession(
            new TestTransportConnection(),
            RpcSessionTestFixture.ServerOptions());
        var service = new CountedFaultingLeaseService();
        var lease = new ServiceLease(service, new ThrowingScope(), disposeService: true);
        var method = typeof(SharpLinkServer).GetMethod(
            "InvokeAcquiredServiceAsync",
            BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new Exception("cannot find leased invocation path");
        IRpcStub stub = synchronousThrow ? new SynchronouslyThrowingStub() : new ThrowingStub();
        Ensure(stub.TryPrepareMethod(1, out var prepared), "the fixture exposes its executor");
        var source = sourceThrowsOnConsume ? new ThrowingCompletedLeaseInvocation() : null;
        RpcGeneratedMethodExecutor execute = source is null ? prepared.Execute : source.Execute;

        // Exercise the actual post-acquisition handoff, not the private cleanup frame.
        var invocationMethod = Activator.CreateInstance(method.GetParameters()[^2].ParameterType,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, binder: null,
            args: [prepared.Descriptor, new RpcMetricIdentity(prepared.Descriptor)], culture: null)
            ?? throw new Exception("cannot construct the registered invocation method");

        Exception failure;
        try
        {
            var invocation = (ValueTask)method.Invoke(server,
            [
                execute,
                lease,
                session,
                new RpcSessionGeneratedServerBridge(session),
                1L,
                ReadOnlySequence<byte>.Empty,
                null,
                CancellationToken.None,
                new SharpLinkCallContextSnapshot(session.Id, authentication: null),
                false,
                invocationMethod,
                default(StreamManager.InputStreamDrain)
            ])!;
            await invocation;
            throw new Exception("expected leased invocation failure");
        }
        catch (Exception exception)
        {
            failure = exception is TargetInvocationException { InnerException: { } inner }
                ? inner
                : exception;
        }

        var expectedHandlerMessage = synchronousThrow ? "handler failed synchronously" : "handler failed";
        Ensure(failure is AggregateException aggregate && aggregate.InnerExceptions is
            [var handlerError, { Message: "lease cleanup failed" }] && handlerError.Message == expectedHandlerMessage,
            "the handler failure precedes the cleanup failure");
        Ensure(service.DisposeCalls == 1, "the leased service is disposed exactly once");
        if (source is not null)
            Ensure(source.Consumptions == 1, "the completed source must not be consumed again after GetResult throws");
    }

    private sealed class CountedFaultingLeaseService : IAsyncDisposable
    {
        internal int DisposeCalls { get; private set; }

        public ValueTask DisposeAsync()
        {
            DisposeCalls++;
            return ValueTask.FromException(new InvalidOperationException("lease cleanup failed"));
        }
    }

    private sealed class ThrowingCompletedLeaseInvocation : IValueTaskSource
    {
        internal int Consumptions { get; private set; }

        internal ValueTask Execute(object service, IRpcGeneratedServerBridge bridge, in RpcMethodDescriptor method,
            long requestId, ReadOnlySequence<byte> arguments, IBufferWriter<byte>? output,
            CancellationToken cancellationToken, in RpcGeneratedEntryDeadline entryDeadline)
            => new(this, 0);

        public ValueTaskSourceStatus GetStatus(short token) => ValueTaskSourceStatus.Succeeded;

        public void GetResult(short token)
        {
            Consumptions++;
            throw new InvalidOperationException("handler failed");
        }

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
            => throw new InvalidOperationException("A completed value must not register its continuation.");
    }

    [Test]
    public async Task FullErrorResponseQueueShouldWaitForCapacityWithoutClosingConnection()
    {
        var output = new BlockingFlushPipeWriter();
        await using var harness = new ServerDispatchHarness(
            new SynchronouslyThrowingStub(), output, maxSendQueueBytes: 1);
        harness.Session.SendHealthCheck(99);
        await output.FlushStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        var operation = harness.Dispatch(1, ProtocolV2FrameFlags.None);

        Ensure(!operation.IsCompleted,
            "a full response queue must move synchronous error dispatch to the capacity-wait slow path");
        Ensure(harness.Session.IsConnected,
            "response backpressure must not close an otherwise healthy session");
        Ensure(harness.GlobalActiveCalls == 1 && harness.Connection.ActiveCalls == 1,
            "the error response must retain both admission slots while waiting for queue capacity");

        output.ReleaseFlush();
        await operation.AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        await harness.Session.FlushSendQueueAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));

        Ensure(harness.Session.IsConnected,
            "the session must remain usable after deferred error-response admission");
        Ensure(harness.GlobalActiveCalls == 0 && harness.Connection.ActiveCalls == 0,
            "deferred error-response completion must release both call counters");
        EnsureResponseFrame(
            output.WrittenMemory,
            harness.Session.RuntimeContext.Protocol,
            requestId: 1,
            expectedError: SharpLinkErrorCode.Internal,
            expectedPayloadByte: null);
    }

    [Test]
    public async Task FullPayloadResponseQueueShouldWaitForCapacityWithoutClosingConnection()
    {
        var output = new BlockingFlushPipeWriter();
        await using var harness = new ServerDispatchHarness(
            new SynchronouslyRespondingStub(), output, maxSendQueueBytes: 1);
        harness.Session.SendHealthCheck(99);
        await output.FlushStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        var operation = harness.Dispatch(2, ProtocolV2FrameFlags.HasReturn);

        Ensure(!operation.IsCompleted,
            "a full response queue must move synchronous payload dispatch to the capacity-wait slow path");
        Ensure(harness.Session.IsConnected,
            "payload-response backpressure must not close an otherwise healthy session");
        Ensure(harness.GlobalActiveCalls == 1 && harness.Connection.ActiveCalls == 1,
            "the payload response must retain both admission slots while waiting for queue capacity");

        output.ReleaseFlush();
        await operation.AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        await harness.Session.FlushSendQueueAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));

        Ensure(harness.Session.IsConnected,
            "the session must remain usable after deferred payload-response admission");
        Ensure(harness.GlobalActiveCalls == 0 && harness.Connection.ActiveCalls == 0,
            "deferred payload-response completion must release both call counters");
        EnsureResponseFrame(
            output.WrittenMemory,
            harness.Session.RuntimeContext.Protocol,
            requestId: 2,
            expectedError: null,
            expectedPayloadByte: SynchronouslyRespondingStub.ResponseByte);
    }

    [Test]
    public async Task AvailableResponseQueueShouldKeepSynchronousDispatchFastPath()
    {
        var output = new Pipe();
        await using var harness = new ServerDispatchHarness(
            new SynchronouslyRespondingStub(), output.Writer, maxSendQueueBytes: 1024);

        var operation = harness.Dispatch(3, ProtocolV2FrameFlags.HasReturn);

        Ensure(operation.IsCompletedSuccessfully,
            "an available response queue must preserve synchronous dispatch completion");
        await operation;
        Ensure(harness.Session.IsConnected, "the synchronous fast path must keep the session healthy");
        Ensure(harness.GlobalActiveCalls == 0 && harness.Connection.ActiveCalls == 0,
            "the synchronous fast path must release both call counters before returning");

        await harness.Session.FlushSendQueueAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        var read = await output.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        EnsureResponseFrame(
            read.Buffer,
            harness.Session.RuntimeContext.Protocol,
            requestId: 3,
            expectedError: null,
            expectedPayloadByte: SynchronouslyRespondingStub.ResponseByte);
        output.Reader.AdvanceTo(read.Buffer.End);
        await output.Reader.CompleteAsync();
    }
}
