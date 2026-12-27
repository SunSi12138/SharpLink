using System.IO.Pipelines;
using System.Reflection;
using SharpLink.Client;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.UnitTests.Client;

public partial class ClientStreamProducerDeadlineTests
{
    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(true, true)]
    public async Task OverflowCancellationLetsAnAlreadyWaitingResponseUseTheWholeConnectionWindow(
        bool duplex, bool deadlineWins)
    {
        const int window = 32768;
        const int limit = 4096;
        const int maxPayload = 65536;
        var clock = new ManualTimeProvider();
        await using var owner = ClientBuilderTestHelper.Build(
            new TestClientTransportFactory(), builder => builder.UseTimeProvider(clock));
        var context = (SharpLinkRuntimeContext)owner.RuntimeContext;
        var input = new Pipe();
        var output = new Pipe();
        await using var session = RpcSessionTestFixture.CreateSessionOverTestTransport(
            "overflow-window-reuse", input.Reader, output.Writer,
            RpcSessionTestFixture.ClientOptions(context), completeHandshake: false);
        RpcSessionTestFixture.CompleteHandshake(session,
            ProtocolV2Capabilities.FlowControl | ProtocolV2Capabilities.CancellationReason,
            maxFramePayloadBytes: maxPayload, streamReceiveWindowBytes: window, connectionReceiveWindowBytes: window);
        using var lifetime = new CancellationTokenSource();
        await using var connection = new ClientConnection(owner, session, lifetime, 8, context);
        using var caller = new CancellationTokenSource();
        var table = connection.PendingCalls;
        var peer = new StreamFlowController(window, window, maxPayload);
        var deadline = deadlineWins ? RpcDeadline.Create(TimeSpan.FromSeconds(1), clock) : default;
        var first = PooledAsyncStreamDispatcher<int>.Rent(caller.Token, Int32Codec.Instance);
        var second = PooledAsyncStreamDispatcher<int>.Rent(default, new WindowLengthCodec());
        var firstLease = first.CapturePhysicalLeaseGeneration();
        var secondLease = second.CapturePhysicalLeaseGeneration();
        var kind = duplex ? PendingCallKind.DuplexStreaming : PendingCallKind.ServerStreaming;
        var a = table.RegisterStream(kind, first, deadline, caller.Token);
        var b = table.RegisterStream(PendingCallKind.ServerStreaming, second, default, default);
        first.SetConsumerAbandonedCallback(connection.ConsumerAbandonedCallback, a);
        second.SetConsumerAbandonedCallback(connection.ConsumerAbandonedCallback, b);
        session.StreamManager.Register(a, 0, first);
        session.StreamManager.Register(b, 0, second);
        var reader = first.GetAsyncEnumerator();
        var waitingReader = second.GetAsyncEnumerator();
        try
        {
            PublishFixtureRequest(session, table, a, deadline, clock);
            PublishFixtureRequest(session, table, b, default, clock);
            var requests = await FlushAndReadDisposalFramesAsync(session, output);
            Ensure(requests.Count == 2 && requests.TrueForAll(frame => frame.Type == ProtocolV2FrameType.Request),
                "both calls must be published on the original session");
            var producer = duplex ? table.GetProducerCancellationToken(a) : default;
            var payload = new ReadOnlySequence<byte>(BitConverter.GetBytes(41));
            var unread = new ReadOnlySequence<byte>(BitConverter.GetBytes(42));
            for (var i = 0; i <= limit; i++)
            {
                Ensure(peer.TryAcquireSendCredit(a, 0, sizeof(int)), "the entire burst must fit");
                await session.StreamManager.DispatchChunkAsync(a, 0, i == limit - 1 ? unread : payload);
            }

            // The rejected item and 4095 deliveries reach the half-window threshold exactly.
            // One more admitted item still occupies four bytes on both sides of this connection.
            var error = first.GetType().GetField("_error", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var overflow = error.GetValue(first);
            Ensure(overflow is SharpLinkException { Code: SharpLinkErrorCode.ResourceExhausted },
                "A must have selected its receive overflow before cancellation");
            for (var i = 1; i < limit; i++)
                Ensure(await reader.MoveNextAsync() && reader.Current == 41, "A lost an admitted item");
            long returned = 0;
            void ReturnCredit(uint bytes)
            {
                returned += bytes;
                peer.ApplyWindowUpdate(a, 0, checked((int)bytes));
            }

            var before = await FlushAndReadDisposalFramesAsync(session, output, onCredit: ReturnCredit);
            Ensure(before.Count == 1 && before[0].Type == ProtocolV2FrameType.WindowUpdate &&
                before[0].RequestId == unchecked((ulong)a) && returned == window / 2 &&
                peer.SendConnectionCredit == window - sizeof(int), "only A's last item may still owe credit");
            var waiting = peer.AcquireSendCreditAsync(b, 0, window, CancellationToken.None).AsTask();
            Ensure(!waiting.IsCompleted && peer.PendingSendCreditWaiterCount == 1,
                "B must already be queued behind A's last four bytes");

            if (deadlineWins)
            {
                clock.AdvanceWithoutRunningTimers(TimeSpan.FromSeconds(1));
                var remote = new ProtocolV2Error(SharpLinkErrorCode.Unavailable, 0, "late error", false);
                Ensure(table.DispatchWireError(a, in remote), "the late error must observe the expired deadline");
            }
            else
                caller.Cancel();

            var reason = deadlineWins ? ProtocolV2CancelReason.DeadlineExceeded : ProtocolV2CancelReason.UserCancellation;
            var frames = await FlushAndReadDisposalFramesAsync(session, output, reason, ReturnCredit);
            Ensure(frames.Count != 0 && frames[^1].Type == ProtocolV2FrameType.Cancel &&
                frames.TrueForAll(frame => frame.RequestId == unchecked((ulong)a)),
                "the published local terminal must cancel only A");
            peer.AbortSendStreams(a, reason);
            peer.CompleteSendStream(a, 0);
            Ensure(waiting.IsCompletedSuccessfully && peer.SendConnectionCredit == 0,
                "the peer must be able to send B immediately after processing Cancel");
            await waiting;

            // Do not resume or dispose A first. A peer processing Cancel refunds its entire
            // debt, so even four bytes left on the receiver would reject this legitimate B.
            await session.StreamManager.DispatchChunkAsync(b, 0, new ReadOnlySequence<byte>(new byte[window]));
            Ensure(frames.Count == 2 && frames[0].Type == ProtocolV2FrameType.WindowUpdate &&
                returned == (limit + 1) * sizeof(int), "one final four-byte update must precede the only Cancel");
            Ensure(reader.Current == 41 && ReferenceEquals(error.GetValue(first), overflow) &&
                (!duplex || producer.IsCancellationRequested), "A lost its Current, first error or producer cancellation");
            peer.CompleteSendStream(b, 0);
            Ensure(table.TryComplete(b, PendingCallCompletionReason.RemoteStreamComplete) &&
                await waitingReader.MoveNextAsync() && waitingReader.Current == window && !await waitingReader.MoveNextAsync(),
                "B must finish on the original session while A is still open");

            var terminal = await CaptureDisposalFailureAsync(reader.MoveNextAsync().AsTask());
            Ensure(deadlineWins ? ReferenceEquals(terminal, overflow) :
                terminal is OperationCanceledException canceled && canceled.CancellationToken == caller.Token,
                "A must not deliver the discarded item or replace the caller's cancellation token");
            await reader.DisposeAsync();
            await waitingReader.DisposeAsync();
            var tail = await FlushAndReadDisposalFramesAsync(session, output, onCredit: bytes =>
            {
                Ensure(bytes == window, "B must return exactly its own full window");
                peer.ApplyWindowUpdate(b, 0, checked((int)bytes));
            });
            Ensure(tail.Count == 1 && tail[0].Type == ProtocolV2FrameType.WindowUpdate &&
                tail[0].RequestId == unchecked((ulong)b) && peer.SendConnectionCredit == window &&
                peer.RetainedSendStreamCount == 0 && session.IsConnected && connection.ActiveCallCount == 0 &&
                session.StreamManager.ActiveStreamCount == 0, "only B may return credit after A's Cancel");
        }
        finally
        {
            table.TryComplete(a, PendingCallCompletionReason.ConsumerAbandoned);
            table.TryComplete(b, PendingCallCompletionReason.ConsumerAbandoned);
            await first.DisposeCapturedLeaseAsync(firstLease);
            await second.DisposeCapturedLeaseAsync(secondLease);
            await output.Reader.CompleteAsync();
            await input.Writer.CompleteAsync();
        }
    }

    private sealed class WindowLengthCodec : IRpcCodec<int>
    {
        public int Deserialize(in ReadOnlySequence<byte> buffer) => checked((int)buffer.Length);
        public void Serialize(in int value, IBufferWriter<byte> buffer) => throw new NotSupportedException();
    }
}
