using System.Buffers.Binary;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;

namespace SharpLink.UnitTests.Server;

public partial class SharpLinkServerInvocationTests
{
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task DispatchRejectionPreservesWireErrorBeforeHandlerEntry(bool expired)
    {
        var output = new Pipe();
        var invoked = false;
        await using var harness = new ServerDispatchHarness(new SynchronouslyRespondingStub(() =>
        {
            invoked = true;
            return ValueTask.CompletedTask;
        }), output.Writer, maxSendQueueBytes: 1024);

        if (expired)
        {
            await harness.Dispatch(7, ProtocolV2FrameFlags.HasReturn | ProtocolV2FrameFlags.HasTimeBudget,
                TimeSpan.Zero);
        }
        else
        {
            var request = new byte[ProtocolV2Constants.RequestPrefixBytes];
            BinaryPrimitives.WriteInt64LittleEndian(request, long.MaxValue);
            BinaryPrimitives.WriteInt64LittleEndian(request.AsSpan(sizeof(long)), 1);
            await PreparedServerDispatchFixture.DispatchRequestPayload(harness.Server, harness.Connection,
                7, ProtocolV2FrameFlags.HasReturn, new ReadOnlySequence<byte>(request));
        }

        Ensure(!invoked, "the handler must not run after rejection");
        await CheckSingleErrorResponseAsync(harness, output.Reader, expired
            ? new(SharpLinkErrorCode.DeadlineExceeded, 0, "Request deadline exceeded before dispatch.", false)
            : new(SharpLinkErrorCode.Unavailable, 0, "The exact private binding is no longer available.", false));
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task HandlerCancellationPublishesOneCanonicalError(bool synchronous)
    {
        var output = new Pipe();
        var source = new PayloadCompletionSource();
        var cancellation = new OperationCanceledException("private handler message");
        if (synchronous)
            source.Fail(cancellation);
        await using var harness = new ServerDispatchHarness(
            new SynchronouslyRespondingStub(() => source.Task), output.Writer, maxSendQueueBytes: 1024);

        var dispatch = harness.Dispatch(7, ProtocolV2FrameFlags.HasReturn);
        if (!synchronous)
        {
            Ensure(!dispatch.IsCompleted, "the handler must suspend before cancellation");
            source.Fail(cancellation);
        }
        await dispatch.AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        Ensure(source.Consumptions == 1, "the cancelled handler must be consumed once");
        await CheckSingleErrorResponseAsync(harness, output.Reader,
            new(SharpLinkErrorCode.Cancelled, 0, "Request canceled.", false));
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    public async Task ResponseTooLargeForNormalQueueSendsOneCapacityError(bool suspend, bool serviceError)
    {
        const int size = 30 * 1024;
        var timeout = TimeSpan.FromSeconds(5);
        var output = new Pipe();
        var source = new PayloadCompletionSource();
        if (serviceError)
            source.Fail(new SharpLinkException(SharpLinkErrorCode.Internal, new string('x', size)));
        else if (!suspend)
            source.Complete();
        await using var harness = new ServerDispatchHarness(
            new SynchronouslyRespondingStub(() => source.Task, responseBytes: size),
            output.Writer, maxSendQueueBytes: 32 * 1024);

        var dispatch = harness.Dispatch(7, ProtocolV2FrameFlags.HasReturn).AsTask();
        if (suspend)
            source.Complete();
        try
        {
            await dispatch.WaitAsync(timeout);
        }
        finally
        {
            // Even the original impossible waiter must be released before harness teardown.
            if (!dispatch.IsCompleted)
            {
                await harness.Session.DisposeAsync().AsTask().WaitAsync(timeout);
                await dispatch.WaitAsync(timeout);
            }
        }
        Ensure(source.Consumptions == 1 && harness.Session.IsConnected,
            "the handler must complete once and leave a usable session");
        await CheckSingleErrorResponseAsync(harness, output.Reader, new(SharpLinkErrorCode.ResourceExhausted,
            SharpLinkErrorDetails.ResourceExhausted.SendQueueCapacity,
            "Response exceeds the session send queue capacity.", false));
    }

    [Test]
    [Arguments(1024, 65536, 1014, true)]
    [Arguments(1024, 65536, 1015, false)]
    [Arguments(1024, 7, 4, false)]
    [Arguments(16389, 65536, 16379, true)]
    [Arguments(16390, 65536, 16380, false)]
    [Arguments(16391, 65536, 16380, true)]
    public async Task ErrorResponseFitsMessageAndPayloadLimits(
        int payloadLimit, int messageLimit, int prefixLength, bool fits)
    {
        var output = new Pipe();
        var prefix = new string('x', prefixLength);
        var error = new SharpLinkException(SharpLinkErrorCode.Internal, 0x7777, prefix + "🙂");
        await using var harness = new ServerDispatchHarness(
            new SynchronouslyRespondingStub(() => ValueTask.FromException(error)), output.Writer,
            maxSendQueueBytes: 32 * 1024, negotiatedMaxFramePayloadBytes: payloadLimit,
            maxErrorMessageBytes: messageLimit);
        await harness.Dispatch(7, ProtocolV2FrameFlags.HasReturn).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        await CheckSingleErrorResponseAsync(harness, output.Reader,
            new(error.Code, error.DetailCode, fits ? error.Message : prefix, !fits));
    }

    [Test]
    [NotInParallel]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task DirectPayloadCancellationWithoutSnapshotSettlesOnce(bool cancellable, bool trace)
    {
        var measurements = new List<(string Name, long Value, string? Status)>();
        using var meter = new MeterListener();
        meter.InstrumentPublished = static (instrument, listener) =>
        {
            if (ReferenceEquals(instrument.Meter, SharpLinkTelemetry.Meter) && instrument.Name is
                "sharplink.calls.started" or "sharplink.calls.active" or "sharplink.calls.failed" or "sharplink.calls.completed")
                listener.EnableMeasurementEvents(instrument);
        };
        meter.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            string? status = null;
            foreach (var tag in tags)
                if (tag.Key == "rpc.sharplink.status")
                    status = tag.Value as string;
            measurements.Add((instrument.Name, value, status));
        });
        meter.Start();

        var caller = Activity.Current;
        var started = 0;
        var stopped = new List<Activity>();
        using var activityListener = new ActivityListener
        {
            ShouldListenTo = source => ReferenceEquals(source, SharpLinkTelemetry.ServerActivitySource),
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            SampleUsingParentId = static (ref ActivityCreationOptions<string> _) => ActivitySamplingResult.AllData,
            ActivityStarted = _ => started++,
            ActivityStopped = stopped.Add
        };
        if (trace)
            ActivitySource.AddActivityListener(activityListener);

        var stub = new DirectPayloadCancellationStub();
        var output = new Pipe();
        await using var harness = new ServerDispatchHarness(stub, output.Writer, maxSendQueueBytes: 1024);
        var flags = ProtocolV2FrameFlags.HasReturn;
        if (cancellable)
            flags |= ProtocolV2FrameFlags.Cancellable;
        var dispatch = harness.Dispatch(7, flags);
        Ensure(stub.Calls == 1 && stub.Snapshot is null && stub.TokenCanBeCanceled == cancellable,
            "the default mapper must allow synchronous entry without a call snapshot");
        await dispatch.AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        await CheckSingleErrorResponseAsync(harness, output.Reader,
            new(SharpLinkErrorCode.Cancelled, 0, "Request canceled.", false));
        Ensure(harness.Connection.PreparedBindings.Snapshot().Users == 0, "the binding must be released");
        Ensure(measurements is [
            ("sharplink.calls.started", 1, null),
            ("sharplink.calls.active", 1, null),
            ("sharplink.calls.failed", 1, "Cancelled"),
            ("sharplink.calls.active", -1, null)],
            "a direct cancellation must record one failed call and balance the active count");
        Ensure(ReferenceEquals(Activity.Current, caller) && (!trace ||
            started == 1 && stopped is [{ Status: ActivityStatusCode.Error, StatusDescription: "Cancelled" }] &&
            Equals(stopped[0].GetTagItem("error.type"), typeof(OperationCanceledException).FullName)),
            "the cancellation span must stop once with the original failure type and restore the caller");
    }

    private sealed class DirectPayloadCancellationStub : IRpcStub
    {
        public long InterfaceHash => 8;
        internal int Calls { get; private set; }
        internal bool TokenCanBeCanceled { get; private set; }
        internal SharpLinkCallContextSnapshot? Snapshot { get; private set; }

        public bool TryPrepareMethod(long methodId, out RpcGeneratedPreparedMethod method)
        {
            method = methodId == 1
                ? new(new RpcMethodDescriptor(InterfaceHash, methodId, RpcMethodKind.Unary, true, false, false, null)
                { SupportsCancellation = true }, Execute)
                { CanOmitCallContext = true }
                : default;
            return methodId == 1;
        }

        private ValueTask Execute(object service, IRpcGeneratedServerBridge bridge, in RpcMethodDescriptor method,
            long requestId, ReadOnlySequence<byte> args, IBufferWriter<byte>? output,
            CancellationToken cancellationToken, in RpcGeneratedEntryDeadline entryDeadline)
        {
            Calls++;
            Snapshot = entryDeadline.Snapshot;
            TokenCanBeCanceled = cancellationToken.CanBeCanceled;
            output!.Write<byte>([0x2A]);
            throw new OperationCanceledException("private handler message", cancellationToken);
        }
    }

    [Test]
    public async Task ServiceResourceErrorPreservesItsOwnDetailAndMessage()
    {
        var output = new Pipe();
        var failure = new SharpLinkException(SharpLinkErrorCode.ResourceExhausted, 0x7777, "service quota");
        await using var harness = new ServerDispatchHarness(
            new SynchronouslyRespondingStub(() => ValueTask.FromException(failure)),
            output.Writer, maxSendQueueBytes: 1024);

        await harness.Dispatch(7, ProtocolV2FrameFlags.HasReturn);
        await CheckSingleErrorResponseAsync(harness, output.Reader,
            new(failure.Code, failure.DetailCode, failure.Message, false));
    }

    [Test]
    [NotInParallel]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task SynchronousPayloadThrowPreservesFailureAndSettlesObserversBeforeMapping(bool meter, bool trace)
    {
        var failure = new SharpLinkException(SharpLinkErrorCode.Unavailable, 0x4321, "temporary service failure");
        var ambient = new AsyncLocal<int> { Value = 1 };
        var callerActivity = Activity.Current;
        var failedCalls = 0L;
        var stopped = 0;
        ActivityStatusCode? status = null;
        using var metrics = new MeterListener();
        metrics.InstrumentPublished = (instrument, listener) =>
        {
            if (ReferenceEquals(instrument.Meter, SharpLinkTelemetry.Meter) && instrument.Name == "sharplink.calls.failed")
                listener.EnableMeasurementEvents(instrument);
        };
        metrics.SetMeasurementEventCallback<long>((_, value, _, _) =>
        {
            failedCalls += value;
            ambient.Value = 2;
        });
        if (meter)
            metrics.Start();
        using var activities = new ActivityListener
        {
            ShouldListenTo = source => ReferenceEquals(source, SharpLinkTelemetry.ServerActivitySource),
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            SampleUsingParentId = static (ref ActivityCreationOptions<string> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                stopped++;
                status = activity.Status;
            }
        };
        if (trace)
            ActivitySource.AddActivityListener(activities);

        var mapper = new PayloadFailureMapper(() =>
            ambient.Value == 1 && ReferenceEquals(Activity.Current, callerActivity) &&
            failedCalls == (meter ? 1 : 0) && stopped == (trace ? 1 : 0) &&
            (!trace || status == ActivityStatusCode.Error));
        var output = new Pipe();
        await using var harness = new ServerDispatchHarness(
            new SynchronouslyRespondingStub(ThrowInHandler, canOmitCallContext: true),
            output.Writer, maxSendQueueBytes: 1024, mapper: mapper);

        var dispatch = harness.Dispatch(7, ProtocolV2FrameFlags.HasReturn);
        Ensure(mapper.Calls == 1 && mapper.ObserversSettled && ReferenceEquals(mapper.Failure, failure),
            "the synchronous mapper must see the original failure after isolated telemetry callbacks");
        Ensure(failure.StackTrace?.Contains(nameof(ThrowInHandler), StringComparison.Ordinal) == true,
            "the service throw site must survive the handoff");
        await dispatch.AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        await CheckSingleErrorResponseAsync(harness, output.Reader,
            new(failure.Code, failure.DetailCode, failure.Message, false));
        Ensure(mapper.Calls == 1 && failedCalls == (meter ? 1 : 0) && stopped == (trace ? 1 : 0),
            "response completion must not report the failure twice");

        [MethodImpl(MethodImplOptions.NoInlining)]
        ValueTask ThrowInHandler() => throw failure;
    }

    private sealed class PayloadFailureMapper(Func<bool> observersSettled) : IRpcExceptionMapper
    {
        internal int Calls { get; private set; }
        internal bool ObserversSettled { get; private set; }
        internal Exception? Failure { get; private set; }

        public SharpLinkException Map(Exception exception, SharpLinkServerInvocationContext context)
        {
            Calls++;
            ObserversSettled = observersSettled();
            Failure = context.Status == SharpLinkInvocationStatus.Failed &&
                ReferenceEquals(context.Exception, exception) ? exception : null;
            return (SharpLinkException)exception;
        }
    }

    private static async Task CheckSingleErrorResponseAsync(
        ServerDispatchHarness harness, PipeReader reader, ProtocolV2Error expected)
    {
        Ensure(harness.GlobalActiveCalls == 0 && harness.Connection.ActiveCalls == 0 &&
            !harness.Connection.CallCancellations.TryGetValue(7, out _), "the call must release all dispatch owners");
        await harness.Session.FlushSendQueueAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        var read = await reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        try
        {
            var bytes = read.Buffer;
            var limits = harness.Session.RuntimeContext.Protocol;
            var flags = ProtocolV2FrameFlags.Error;
            if (expected.IsTruncated)
                flags |= ProtocolV2FrameFlags.Truncated;
            Ensure(ProtocolV2FrameParser.TryReadFrame(ref bytes, limits, harness.Session.NegotiatedMaxFramePayloadBytes,
                    out var header, out var payload) && bytes.IsEmpty && header.RequestId == 7 &&
                header.Type == ProtocolV2FrameType.Response && header.Flags == flags,
                "expected exactly one bounded error response for this call");
            var error = ProtocolV2PayloadCodec.ReadError(payload, header.Flags, limits.MaxErrorMessageBytes);
            Ensure(error == expected, $"expected {expected}, got {error}");
        }
        finally
        {
            reader.AdvanceTo(read.Buffer.End);
            await reader.CompleteAsync();
        }
    }
}
