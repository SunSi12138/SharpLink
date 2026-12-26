using System.Buffers.Binary;
using System.IO.Pipelines;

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
