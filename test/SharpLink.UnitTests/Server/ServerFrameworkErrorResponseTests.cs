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
            Ensure(ProtocolV2FrameParser.TryReadFrame(ref bytes, limits, out var header, out var payload) &&
                bytes.IsEmpty && header.RequestId == 7 && header.Type == ProtocolV2FrameType.Response &&
                header.Flags == ProtocolV2FrameFlags.Error, "expected exactly one error response for this call");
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
