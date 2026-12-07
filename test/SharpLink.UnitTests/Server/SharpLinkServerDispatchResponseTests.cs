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

namespace SharpLink.UnitTests.Server;

public partial class SharpLinkServerInvocationTests
{
    [Test]
    public async Task FailedInvocationShouldPreserveLeaseCleanupFailure()
    {
        await using var server = SharpLinkServerBuilder.Create().UseGeneratedManifestSource(FixedGeneratedManifestSource.Empty)
            .DisableAutomaticServiceRegistration()
            .UseTransport(new IdleListener())
            .Build();
        await using var session = new RpcSession(
            new TestTransportConnection(),
            RpcSessionTestFixture.ServerOptions());
        var lease = new ServiceLease(
            new ThrowingService(),
            new ThrowingScope(),
            disposeService: true);
        var method = typeof(SharpLinkServer).GetMethod(
            "InvokeServiceWithLeaseAsync",
            BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new Exception("cannot find leased invocation path");
        Ensure(new ThrowingStub().TryPrepareMethod(1, out var prepared), "the fixture exposes its executor");

        // The invocation entry now carries its registered numeric metric identity.
        var invocationMethod = Activator.CreateInstance(method.GetParameters()[^1].ParameterType,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, binder: null,
            args: [prepared.Descriptor, new RpcMetricIdentity(prepared.Descriptor)], culture: null)
            ?? throw new Exception("cannot construct the registered invocation method");

        Exception failure;
        try
        {
            var invocation = (ValueTask)method.Invoke(server,
            [
                prepared.Execute,
                lease,
                session,
                new RpcSessionGeneratedServerBridge(session),
                1L,
                ReadOnlySequence<byte>.Empty,
                null,
                CancellationToken.None,
                new SharpLinkCallContextSnapshot(session.Id, authentication: null),
                false,
                invocationMethod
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

        Ensure(ContainsMessage(failure, "handler failed"),
            "leased invocation must retain the handler failure");
        Ensure(ContainsMessage(failure, "lease cleanup failed"),
            "leased invocation must retain the lease cleanup failure");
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

    private static async Task VerifyAcceptedResponseFlushDuringStopAsync(bool expire)
    {
        const ulong id = 83;
        var clock = new ManualTimeProvider();
        var output = new BlockingFlushPipeWriter();
        await using var harness = new ServerDispatchHarness(new SynchronouslyRespondingStub(), output,
            maxSendQueueBytes: 65536, timeProvider: clock);
        harness.RegisterConnectionForStop();
        var connectionToken = harness.Connection.ConnectionToken;
        await harness.Dispatch((long)id, ProtocolV2FrameFlags.HasReturn);
        await output.FlushStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        EnsureResponseFrame(output.WrittenMemory, harness.Session.RuntimeContext.Protocol, id,
            expectedError: null, expectedPayloadByte: SynchronouslyRespondingStub.ResponseByte);
        Ensure(harness.GlobalActiveCalls == 0 && harness.Connection.ActiveCalls == 0,
            "the accepted response is in the physical flush after both call counts reached zero");

        var stop = harness.Server.StopAsync(TimeSpan.FromSeconds(2)).AsTask();
        try
        {
            Ensure(harness.Server.CallsDrainedForDiagnostics.IsCompletedSuccessfully,
                "the logical calls have drained");
            Ensure(!stop.IsCompleted && !connectionToken.IsCancellationRequested,
                $"closed before the held response flush: stop={stop.Status}, connectionCanceled={connectionToken.IsCancellationRequested}");
            if (expire)
            {
                clock.Advance(TimeSpan.FromMilliseconds(1999));
                Ensure(!connectionToken.IsCancellationRequested, "the full original grace is available for flushing");
                clock.Advance(TimeSpan.FromMilliseconds(1));
            }
            else
            {
                output.ReleaseFlush();
            }
            await stop.WaitAsync(TimeSpan.FromSeconds(5));
            Ensure(connectionToken.IsCancellationRequested, "the session closes after flush or expiry");
        }
        finally
        {
            output.ReleaseFlush();
        }
    }

    [Test]
    public async Task AvailableResponseQueueShouldKeepSynchronousDispatchFastPath()
    {
        await VerifySynchronousResponseDispatchAsync();
        // Completion returns the call counters before physical delivery. Exercise both
        // shutdown outcomes while the accepted response is still inside FlushAsync.
        await VerifyAcceptedResponseFlushDuringStopAsync(expire: false);
        await VerifyAcceptedResponseFlushDuringStopAsync(expire: true);
    }

    private static async Task VerifySynchronousResponseDispatchAsync()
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
