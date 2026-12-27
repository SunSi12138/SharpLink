using System.Buffers.Binary;
using System.IO.Pipelines;
using System.Reflection;
using SharpLink.Client;

namespace SharpLink.UnitTests.Client;

public partial class ClientStreamProducerDeadlineTests
{
    [Test]
    [Arguments(false, true, false)]
    [Arguments(true, true, false)]
    [Arguments(true, true, true)]
    [Arguments(true, false, true)]
    public async Task CompressedResponseStreamFailureRetiresOnlyItsOwnCreditBeforeCancel(
        bool duplex, bool published, bool disposeDuringCancellation)
    {
        var provider = new FailingStreamDecompressor(duplex);
        await using var owner = ClientBuilderTestHelper.Build(new TestClientTransportFactory(),
            builder => builder.UseRuntime(options => options.Compression.Providers.Add(provider)));
        var context = (SharpLinkRuntimeContext)owner.RuntimeContext;
        var input = new Pipe();
        var output = new Pipe();
        await using var session = RpcSessionTestFixture.CreateSessionOverTestTransport(
            "response-stream-decode", input.Reader, output.Writer,
            RpcSessionTestFixture.ClientOptions(context), completeHandshake: false);
        RpcSessionTestFixture.CompleteHandshake(session,
            ProtocolV2Capabilities.Compression | ProtocolV2Capabilities.FlowControl |
            ProtocolV2Capabilities.CancellationReason, streamReceiveWindowBytes: 64, connectionReceiveWindowBytes: 64,
            compressionBinding: new SharpLinkCompressionProviderBinding(provider.WireProfile, provider));
        using var lifetime = new CancellationTokenSource();
        await using var connection = new ClientConnection(owner, session, lifetime, 8, context);
        var table = connection.PendingCalls;
        var dispatcher = PooledAsyncStreamDispatcher<int>.Rent(default, Int32Codec.Instance);
        var generation = dispatcher.CapturePhysicalLeaseGeneration();
        var reader = dispatcher.GetAsyncEnumerator();
        var kind = duplex ? PendingCallKind.DuplexStreaming : PendingCallKind.ServerStreaming;
        var id = table.RegisterStream(kind, dispatcher, default, default);
        dispatcher.SetConsumerAbandonedCallback(connection.ConsumerAbandonedCallback, id);
        session.StreamManager.Register(id, 0, dispatcher);
        try
        {
            if (published)
            {
                PublishFixtureRequest(session, table, id, default, TimeProvider.System);
                // A real peer cannot send StreamData before receiving the Request.
                // Otherwise the progress queue can emit its credit before the Request.
                await session.FlushSendQueueAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            }

            var returns = 0;
            var returnedInCallback = false;
            Task? disposal = null;
            dispatcher.SetAfterReturnTransitionForTests(() => Interlocked.Increment(ref returns));
            using var callback = disposeDuringCancellation
                ? table.GetProducerCancellationToken(id).Register(() =>
                {
                    disposal = reader.DisposeAsync().AsTask();
                    // Detach the old route while producer cancellation is still on the
                    // stack. The decode owner must retain this rental until retirement.
                    session.StreamManager.Unregister(id, 0);
                    returnedInCallback = Volatile.Read(ref returns) != 0;
                })
                : default;

            await RunFailedResponseDecodeAsync(owner, connection, input, id, published);
            Ensure(provider.Attempts == 2 && session.IsConnected && !table.Contains(id) &&
                connection.ActiveCallCount == 0 && session.StreamManager.ActiveStreamCount == 0,
                "a repeated corrupt frame must leave the receive loop usable and the call retired");
            if (disposeDuringCancellation)
            {
                Ensure(disposal is { IsCompletedSuccessfully: true } && !returnedInCallback,
                    "reentrant disposal must finish without recycling the producer's response lease");
            }
            else
            {
                var failure = await CaptureDisposalFailureAsync(reader.MoveNextAsync().AsTask());
                var code = duplex ? SharpLinkErrorCode.Internal : SharpLinkErrorCode.DataLoss;
                Ensure(failure is SharpLinkException error && error.Code == code &&
                    ReferenceEquals(error.InnerException, provider.Failure),
                    "the original decode error must preempt delivery of the buffered item");
                await reader.DisposeAsync();
            }
            Ensure(returns == 1, "the old rental must return exactly once");
            long credit = 0;
            var frames = await FlushAndReadDisposalFramesAsync(session, output,
                ProtocolV2CancelReason.ConsumerAbandoned, bytes => credit += bytes);
            // Only the successfully decoded item entered receive accounting.
            Ensure(published
                ? frames.Count == 3 && frames[0].Type == ProtocolV2FrameType.Request &&
                    frames[1].Type == ProtocolV2FrameType.WindowUpdate && frames[2].Type == ProtocolV2FrameType.Cancel &&
                    frames.TrueForAll(frame => frame.RequestId == unchecked((ulong)id)) && credit == sizeof(int)
                : frames.Count == 0,
                $"expected one credit return before Cancel only for a published request (published={published}, " +
                $"credit={credit}, frames={string.Join(", ", frames.ConvertAll(frame => frame.Type))})");
        }
        finally
        {
            table.TryComplete(id, PendingCallCompletionReason.ConsumerAbandoned);
            await dispatcher.DisposeCapturedLeaseAsync(generation);
            await input.Writer.CompleteAsync();
            await output.Reader.CompleteAsync();
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CorruptStreamDataCannotClaimACallWithoutAResponseStream(bool clientStreaming)
    {
        var provider = new FailingStreamDecompressor(clientStreaming);
        await using var owner = ClientBuilderTestHelper.Build(new TestClientTransportFactory(),
            builder => builder.UseRuntime(options => options.Compression.Providers.Add(provider)));
        var context = (SharpLinkRuntimeContext)owner.RuntimeContext;
        var input = new Pipe();
        var output = new Pipe();
        await using var session = RpcSessionTestFixture.CreateSessionOverTestTransport(
            "unexpected-response-stream", input.Reader, output.Writer,
            RpcSessionTestFixture.ClientOptions(context), completeHandshake: false);
        RpcSessionTestFixture.CompleteHandshake(session,
            ProtocolV2Capabilities.Compression | ProtocolV2Capabilities.FlowControl |
            ProtocolV2Capabilities.CancellationReason, streamReceiveWindowBytes: 64, connectionReceiveWindowBytes: 64,
            compressionBinding: new SharpLinkCompressionProviderBinding(provider.WireProfile, provider));
        using var lifetime = new CancellationTokenSource();
        await using var connection = new ClientConnection(owner, session, lifetime, 8, context);
        var table = connection.PendingCalls;
        var kind = clientStreaming ? PendingCallKind.ClientStreaming : PendingCallKind.Unary;
        var operation = table.Rent(Int32Codec.Instance, kind, default, default, out var id);
        var result = operation.AsValueTask().AsTask();
        try
        {
            PublishFixtureRequest(session, table, id, default, TimeProvider.System);
            // Send raw and corrupt compressed StreamData for the same request before
            // its valid scalar Response. Neither frame belongs to a response stream.
            await RunFailedResponseDecodeAsync(owner, connection, input, id, includeItem: true, response: 42);
            Ensure(await result.WaitAsync(TimeSpan.FromSeconds(5)) == 42 && session.IsConnected &&
                connection.ActiveCallCount == 0, "only the matching scalar Response may complete the call");
            var frames = await FlushAndReadDisposalFramesAsync(session, output);
            Ensure(frames.Count == 1 && frames[0].Type == ProtocolV2FrameType.Request &&
                frames[0].RequestId == unchecked((ulong)id), "unexpected stream data must not earn credit or Cancel");
        }
        finally
        {
            table.TryComplete(id, PendingCallCompletionReason.UserCancellation);
            _ = await CaptureDisposalFailureAsync(result);
            await input.Writer.CompleteAsync();
            await output.Reader.CompleteAsync();
        }
    }

    private static async Task RunFailedResponseDecodeAsync(
        SharpLinkClient owner, ClientConnection connection, Pipe input, long id, bool includeItem, int? response = null)
    {
        using var frames = new PooledByteBufferWriter();
        if (includeItem)
        {
            var item = ProtocolV2FrameWriter.BeginFrame(frames, ProtocolV2FrameType.StreamData,
                ProtocolV2FrameFlags.None, unchecked((ulong)id));
            frames.Write(new byte[sizeof(ushort) + sizeof(int)]);
            ProtocolV2FrameWriter.EndFrame(frames, item);
        }
        var envelope = new byte[sizeof(ushort) + sizeof(uint) + 1];
        BinaryPrimitives.WriteUInt32LittleEndian(envelope.AsSpan(sizeof(ushort)), 13);
        for (var i = 0; i < 2; i++)
        {
            var data = ProtocolV2FrameWriter.BeginFrame(frames, ProtocolV2FrameType.StreamData,
                ProtocolV2FrameFlags.Compressed, unchecked((ulong)id));
            frames.Write(envelope);
            ProtocolV2FrameWriter.EndFrame(frames, data);
        }
        if (response is { } value)
        {
            var reply = ProtocolV2FrameWriter.BeginFrame(frames, ProtocolV2FrameType.Response,
                ProtocolV2FrameFlags.None, unchecked((ulong)id));
            Int32Codec.Instance.Serialize(value, frames);
            ProtocolV2FrameWriter.EndFrame(frames, reply);
        }
        // Preload one complete read. All dispatches above are synchronous, so the
        // loop's first suspension is the next empty pipe read. Cancel only that read.
        await input.Writer.WriteAsync(frames.WrittenMemory);
        using var stop = new CancellationTokenSource();
        var method = typeof(SharpLinkClient).GetMethod("ProcessRequestLoop",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        var loop = (Task)method.Invoke(owner, [connection, stop.Token])!;
        stop.Cancel();
        Ensure(await CaptureDisposalFailureAsync(loop) is OperationCanceledException,
            "only the controlled read cancellation may stop the client loop");
    }

    private sealed class FailingStreamDecompressor(bool internalError) : ISharpLinkCompressionProvider
    {
        public string WireProfile => "test.response-stream-decode/v1";
        internal Exception Failure { get; } = internalError
            ? new InvalidOperationException("provider failed")
            : new InvalidDataException("corrupt response");
        internal int Attempts { get; private set; }

        public bool TryCompress(ReadOnlySequence<byte> input, IBufferWriter<byte> output, int maxOutputBytes,
            CancellationToken cancellationToken = default) => false;

        public void Decompress(ReadOnlySequence<byte> input, IBufferWriter<byte> output, int maxOutputBytes,
            CancellationToken cancellationToken = default)
        {
            Attempts++;
            throw Failure;
        }
    }
}
