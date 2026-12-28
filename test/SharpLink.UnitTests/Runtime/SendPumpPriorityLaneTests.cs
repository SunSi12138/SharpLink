using System.Buffers;
using System.Buffers.Binary;
using System.IO.Pipelines;
using FrameType = SharpLink.Abstractions.ProtocolV2FrameType;
using static SharpLink.UnitTests.Runtime.BackpressuredSendOwnershipTests;

namespace SharpLink.UnitTests.Runtime;

public sealed class SendPumpPriorityLaneTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    [Test]
    public async Task SaturatedStreamLeavesSeparateResponseAndControlCapacityAndFlushWaitsForAllLanes()
    {
        const int budget = 32 * 1024;
        const int reserve = 4096;
        const int smallFrame = 64;
        using var context = new SharpLinkRuntimeContextBuilder().Configure(options =>
        {
            options.FlowControl.MaxSendQueueBytes = budget;
            options.PerformanceProfile = SharpLinkPerformanceProfile.LowLatency;
        }).Build(includeGeneratedAssemblyCatalog: false);
        var input = new Pipe();
        var output = new Pipe();
        var gate = new GatePipeWriter(output.Writer);
        await using var session = RpcSessionTestFixture.CreateSessionOverTestTransport(
            "four-lanes", input.Reader, gate, RpcSessionTestFixture.ClientOptions(context));

        try
        {
            session.SendPacket(Frame(FrameType.Response, 1, smallFrame));
            await gate.FirstFlushEntered.Task.WaitAsync(Limit);
            session.SendPacket(Frame(FrameType.StreamData, 3, budget - 2 * reserve - 4 * smallFrame));
            session.SendPacket(Frame(FrameType.StreamComplete, 3, smallFrame));
            session.SendPacket(Frame(FrameType.Request, 5, smallFrame));
            session.SendPacket(Frame(FrameType.Request, 6, smallFrame));
            AssertFull(FrameType.Request);
            session.SendPacket(Frame(FrameType.Response, 7, reserve));
            AssertFull(FrameType.Response);
            session.SendPacket(Frame(FrameType.Ping, 0, ProtocolV3Constants.HeaderBytes));
            session.SendCancelAsync(5, ProtocolV2CancelReason.UserCancellation);
            // The reverse pump hands its encoded Cancel to the physical pump
            // with a receipt. Both normal and response budgets are still full.
            using var reverseCancel = new PooledByteBufferWriter();
            using (reverseCancel.BeginPacketScope(FrameType.Cancel, ProtocolV2FrameFlags.None, 6)) { }
            var forwarded = session.ForwardPeerFrameAsync(reverseCancel.WrittenMemory, default).AsTask();
            await Assert.That(session.QueuedSendBytes).IsEqualTo(
                (long)budget - reserve + 3 * ProtocolV3Constants.HeaderBytes);
            await Assert.That(forwarded.IsCompleted).IsFalse();
            var flush = session.FlushSendQueueAsync().AsTask();
            await Assert.That(flush.IsCompleted).IsFalse();
            gate.Release();
            await Task.WhenAll(forwarded, flush).WaitAsync(Limit);
            await Assert.That(session.QueuedSendBytes).IsEqualTo(0L);

            var read = await output.Reader.ReadAsync().AsTask().WaitAsync(Limit);
            try
            {
                var frames = new List<(FrameType, ulong)>();
                var bytes = read.Buffer.ToArray();
                var offset = 0;
                while (offset < bytes.Length)
                {
                    frames.Add(((FrameType)bytes[offset + 1],
                        BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(offset + 8))));
                    offset += ProtocolV3Constants.HeaderBytes +
                        BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(offset + 4));
                }
                await Assert.That(offset).IsEqualTo(bytes.Length);
                await Assert.That(frames is [(FrameType.Response, 1), (FrameType.Ping, 0),
                    (FrameType.Response, 7), (FrameType.Request, 5), (FrameType.Request, 6),
                    (FrameType.Cancel, 5), (FrameType.Cancel, 6),
                    (FrameType.StreamData, 3), (FrameType.StreamComplete, 3)]).IsTrue();
            }
            finally
            {
                output.Reader.AdvanceTo(read.Buffer.End);
            }
        }
        finally
        {
            gate.Release();
            await input.Writer.CompleteAsync();
            await output.Reader.CompleteAsync();
        }

        IRpcByteBufferWriter Frame(FrameType type, ulong id, int size)
        {
            var writer = context.Buffers.Rent();
            using (writer.BeginPacketScope(type, ProtocolV2FrameFlags.None, id))
            {
                var payload = size - ProtocolV3Constants.HeaderBytes;
                writer.GetSpan(payload)[..payload].Clear();
                writer.Advance(payload);
            }
            return writer;
        }

        void AssertFull(FrameType type)
        {
            try
            {
                session.SendPacket(Frame(type, 9, smallFrame));
            }
            catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.ResourceExhausted)
            {
                return;
            }
            throw new InvalidOperationException($"The {type} lane used the next lane's reserved capacity.");
        }
    }
}
