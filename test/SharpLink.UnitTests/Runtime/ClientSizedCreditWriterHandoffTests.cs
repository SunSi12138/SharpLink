
using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Linq;
using System.Reflection;

namespace SharpLink.UnitTests.Runtime;

public sealed class ClientSizedCreditWriterHandoffTests
{
    private const int Payload = 512;
    private const int ConnectionWindow = 2048;
    private const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(8);

    [Test]
    public Task QueueFullReturnsUnpublishedWriterAfterRealCreditWait() => VerifyRejectionAsync(full: true);

    [Test]
    public Task QueueClosedReturnsUnpublishedWriterAfterRealCreditWait() => VerifyRejectionAsync(full: false);

    private static async Task VerifyRejectionAsync(bool full)
    {
        using var context = new SharpLinkRuntimeContextBuilder()
            .Configure(options => options.FlowControl.MaxSendQueueBytes = 1024)
            .Build(includeGeneratedAssemblyCatalog: false);
        var input = new Pipe();
        var output = new Pipe(new PipeOptions(pauseWriterThreshold: 1, resumeWriterThreshold: 1));
        await using var session = RpcSessionTestFixture.CreateSessionOverTestTransport(
            "client-sized-credit-rejection", input.Reader, output.Writer,
            RpcSessionTestFixture.ClientOptions(context), completeHandshake: false);
        RpcSessionTestFixture.CompleteHandshake(session, ProtocolV2Capabilities.FlowControl,
            streamReceiveWindowBytes: Payload, connectionReceiveWindowBytes: ConnectionWindow);
        var state = (RpcSessionProtocolState)typeof(RpcSession).GetField("_protocolState", Private)!.GetValue(session)!;
        var flow = state.FlowController!;
        var codec = new SnapshotCodec();
        using var token = new CancellationTokenSource();
        try
        {
            ReadResult occupyingFrame = default;
            if (full)
            {
                var occupying = session.RentFrameWriter();
                using (occupying.BeginPacketScope(ProtocolV2FrameType.Response, ProtocolV2FrameFlags.None, 99))
                {
                    occupying.GetSpan(800)[..800].Clear();
                    occupying.Advance(800);
                }

                session.SendPacket(occupying);
                occupyingFrame = await output.Reader.ReadAsync().AsTask().WaitAsync(Bound);
                Require(session.QueuedSendBytes >= 800, "the original pending flush must occupy send queue capacity");
            }

            await flow.AcquireSendCreditAsync(71, 1, Payload, CancellationToken.None);
            var send = session.SendClientStreamChunkAsync(71, 1, 7, codec, codec, default, TimeProvider.System,
                token.Token, RpcSession.ClientSizedCreditMode<int>.ForSerialGeneratedProducer(true));
            Require(!send.IsCompleted && flow.PendingSendCreditWaiterCount == 1 && Charged(flow) == 1 &&
                    codec.Writer is null && codec.Releases == 0,
                "the original client item must wait on a slot before a writer exists");

            if (!full)
            {
                var pump = typeof(RpcSession).GetMethod("GetOrCreatePump", Private)!.Invoke(session, null)!;
                pump.GetType().GetMethod("Stop")!.Invoke(pump, null);
            }

            flow.ReturnUnsentCredit(71, 1, Payload);
            SharpLinkErrorCode? failure = null;
            try { await send.AsTask().WaitAsync(Bound); }
            catch (SharpLinkException ex) { failure = ex.Code; }

            var expected = full ? SharpLinkErrorCode.ResourceExhausted : SharpLinkErrorCode.ConnectionClosed;
            Require(failure == expected && codec.Writer is not null && codec.Releases == 1,
                $"expected {expected} after granting the original slot; observed {failure}");
            Require(PoolCopies(context.Buffers, codec.Writer!) == 1 && flow.SendConnectionCredit == ConnectionWindow &&
                    flow.PendingSendCreditWaiterCount == 0, "a rejected writer must return once with its unsent debit");

            if (full)
            {
                var remaining = occupyingFrame.Buffer;
                Require(ProtocolV2FrameParser.TryReadFrame(ref remaining, context.Protocol, out var h, out _) &&
                        remaining.IsEmpty && h.Type == ProtocolV2FrameType.Response && h.RequestId == 99,
                    "only the frame that already owned queue capacity may survive");
                output.Reader.AdvanceTo(occupyingFrame.Buffer.End);
                await session.FlushSendQueueAsync().AsTask().WaitAsync(Bound);
            }

            session.CompleteSendStream(71, 1);
            Require(flow.SendConnectionCredit == ConnectionWindow && flow.ActiveSendStreamCount == 0 &&
                    flow.RetainedSendStreamCount == 0 && flow.PendingSendCreditWaiterCount == 0 &&
                    session.QueuedSendBytes == 0 && PoolCopies(context.Buffers, codec.Writer!) == 1,
                "rejection must retire the original direction without a second writer or credit return");
        }
        finally
        {
            await output.Reader.CompleteAsync();
            await input.Writer.CompleteAsync();
        }
    }

    private static int Charged(StreamFlowController flow)
        => (int)typeof(StreamFlowController).GetField("_chargedSizedCreditSlots", Private)!.GetValue(flow)!;

    private static int PoolCopies(SharpLinkBufferWriterPool pool, IRpcByteBufferWriter writer)
        => ((ConcurrentQueue<PooledByteBufferWriter>)typeof(SharpLinkBufferWriterPool)
                .GetField("_pool", Private)!.GetValue(pool)!)
            .Count(candidate => ReferenceEquals(candidate, writer));

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private sealed class SnapshotCodec : IRpcCodec<int>, IRpcSizedCodec<int>, IRpcSizedCodecSnapshot
    {
        public bool CanExactSize => true;
        internal IRpcByteBufferWriter? Writer;
        internal int Releases;

        public bool TryGetEncodedSize(in int value, out int size)
        {
            size = Payload;
            return true;
        }

        public bool TryGetEncodedSize(in int value, out int size, out IRpcSizedCodecSnapshot? snapshot)
        {
            snapshot = this;
            return TryGetEncodedSize(value, out size);
        }

        public void SerializeSized(in int value, IBufferWriter<byte> buffer, int size, IRpcSizedCodecSnapshot? snapshot)
        {
            Require(ReferenceEquals(snapshot, this) && size == Payload, "the pending snapshot changed ownership");
            Writer = (IRpcByteBufferWriter)buffer;
            buffer.GetSpan(size)[..size].Fill((byte)value);
            buffer.Advance(size);
        }

        public void ReleaseSnapshot(IRpcSizedCodecSnapshot? snapshot)
        {
            Require(ReferenceEquals(snapshot, this), "unexpected snapshot released");
            Releases++;
        }

        public void Serialize(in int value, IBufferWriter<byte> buffer) => throw new NotSupportedException();
        public int Deserialize(in ReadOnlySequence<byte> buffer) => throw new NotSupportedException();
    }
}
