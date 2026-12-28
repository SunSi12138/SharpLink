using System.Diagnostics.Metrics;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using CountingFrame = SharpLink.UnitTests.Runtime.SendPumpPooledFlushTests.CountingFrame;

namespace SharpLink.UnitTests.Runtime;

public sealed class SocketBatchSendTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task OnlyTheLastTcpSegmentMayCrossThePrefixLimit(bool marker)
    {
        const int limit = 16 * 1024;
        using var owner = new PooledByteBufferWriter(2 * limit + 1);
        owner.GetSpan(2 * limit + 1)[..(2 * limit + 1)].Clear();
        owner.Advance(2 * limit + 1);
        using var empty = new PooledByteBufferWriter();
        using var managed = new UnreadableMemoryManager();

        await Assert.That(Plan(16, limit - 21, 22)).IsEqualTo((0, -1));
        await Assert.That(Plan(17, limit - 22, 22)).IsEqualTo((limit, -1));
        await Assert.That(Plan(17, limit - 21, 22)).IsEqualTo((limit - 21, 16));
        await Assert.That(Plan(17, limit, limit)).IsEqualTo((limit, 16));
        await Assert.That(Plan(17, limit, limit + 1)).IsEqualTo((0, -1));
        await Assert.That(Plan(17, limit + 1, 22)).IsEqualTo((0, -1));
        await Assert.That(Plan(745, 744 * 22, 22)).IsEqualTo((16_368, 744));
        await Assert.That(Plan(745, 744 * 22, 22, plainTcp: false)).IsEqualTo((0, -1));
        await Assert.That(Plan(17, limit - 22, 22, plainTcp: false)).IsEqualTo((limit, -1));

        // Either part may be backed by a custom manager. Planning must
        // preserve direct submission without touching the managed payload.
        await Assert.That(Plan(17, limit - 21, 22, managedIndex: 0)).IsEqualTo((0, -1));
        await Assert.That(Plan(17, limit - 21, 22, managedIndex: 16)).IsEqualTo((0, -1));

        (int Length, int Tail) Plan(int count, int prefix, int last, bool plainTcp = true, int managedIndex = -1)
        {
            var batch = new OwnedFrame[count + (marker ? 1 : 0)];
            var remaining = owner.WrittenMemory[..prefix];
            for (var i = 0; i < count - 1; i++)
            {
                var size = remaining.Length / (count - 1 - i);
                batch[i] = new OwnedFrame(owner, remaining[..size], RpcFramePriority.BulkStream);
                remaining = remaining[size..];
            }
            batch[count - 1] = new OwnedFrame(owner, owner.WrittenMemory.Slice(prefix, last), RpcFramePriority.BulkStream);
            if (managedIndex >= 0)
                batch[managedIndex] = new OwnedFrame(owner, managed.Borrow(batch[managedIndex].Length),
                    RpcFramePriority.BulkStream);
            if (marker)
                batch[^1] = new OwnedFrame(empty, true, null, RpcFramePriority.BulkStream);
            var length = RpcSession.SocketBatchCopyLength(batch, plainTcp, out var tail);
            return (length, tail);
        }
    }

    [Test]
    [NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public async Task PlainTcpAlternatesCopiedAndDirectBatchesWithoutReorderingOrChargingFlushMarkers(
        bool responses)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(1);
        using var sender = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        await sender.ConnectAsync(listener.LocalEndPoint!, token);
        using var receiver = await listener.AcceptAsync(token);
        await using var input = new NetworkStream(receiver, ownsSocket: false);
        await using var output = new ObservedNetworkStream(sender);

        // Neither the frozen clock nor the threshold can flush these batches.
        // A marker or an explicit frame receipt determines each physical boundary.
        var clock = new ManualTimeProvider();
        using var context = new SharpLinkRuntimeContextBuilder().UseTimeProvider(clock)
            .Build(includeGeneratedAssemblyCatalog: false);
        var policy = new RpcSessionFlushOptions(1024 * 1024, TimeSpan.FromSeconds(30));
        var options = responses
            ? RpcSessionTestFixture.ServerOptions(context, policy)
            : RpcSessionTestFixture.ClientOptions(context, policy);
        await using var session = new RpcSession(new SocketTransportConnection(sender, output), options);
        RpcSessionTestFixture.CompleteHandshake(session);

        long sentBytes = 0, queuedBytes = 0, expectedBytes = 0;
        using var meter = new MeterListener();
        meter.InstrumentPublished = (instrument, subscriber) =>
        {
            if (ReferenceEquals(instrument.Meter, SharpLinkTelemetry.Meter) &&
                instrument.Name is "sharplink.transport.bytes.sent" or "sharplink.send.queue.bytes")
                subscriber.EnableMeasurementEvents(instrument);
        };
        meter.SetMeasurementEventCallback<long>((instrument, value, _, _) =>
        {
            if (instrument.Name == "sharplink.transport.bytes.sent")
                Interlocked.Add(ref sentBytes, value);
            else
                Interlocked.Add(ref queuedBytes, value);
        });
        meter.Start();

        ulong id = 0;
        const int copyLimit = 16 * 1024;
        await BatchAsync(32, copyLimit, copied: true);
        await BatchAsync(1, 64, copied: false);
        await BatchAsync(2, 128, copied: true, useMarker: false);
        // The initial single frame installed a small descriptor cache. A
        // full 32-segment write would grow it. A prefix plus tail reuses it.
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var pump = typeof(RpcSession).GetField("_pump", flags)!.GetValue(session)!;
        var cacheField = pump.GetType().GetField("_vectoredSegments", flags)!;
        var cache = (ReadOnlyMemory<byte>[])cacheField.GetValue(pump)!;
        await BatchAsync(32, copyLimit + 1, copied: false);
        await BatchAsync(32, copyLimit + 1, copied: false, useMarker: false);
        await BatchAsync(745, 745 * 22, copied: false, useMarker: responses, stream: true);
        await Assert.That(ReferenceEquals(cacheField.GetValue(pump), cache)).IsTrue();
        await Assert.That(cache.All(static segment => segment.Equals(default(ReadOnlyMemory<byte>)))).IsTrue();
        await BatchAsync(40, 2560, copied: true);
        await BatchAsync(1, copyLimit + 1, copied: false, useMarker: false);

        // Half-close after the final standalone marker to prove that no extra
        // bytes are waiting on the wire, even if they arrived in a later read.
        await session.FlushSendQueueAsync(token);
        sender.Shutdown(SocketShutdown.Send);
        var trailing = await input.ReadAsync(new byte[1], token);
        await Assert.That(trailing).IsEqualTo(0);
        await Assert.That(output.WriteCount).IsEqualTo(3);
        await Assert.That(Interlocked.Read(ref sentBytes)).IsEqualTo(expectedBytes);
        await Assert.That(Interlocked.Read(ref queuedBytes)).IsEqualTo(0L);
        await Assert.That(session.QueuedSendBytes).IsEqualTo(0L);

        // The peer has already observed EOF. Close the local socket before
        // submitting another prefix and tail so failure cannot race a peer reset.
        sender.Dispose();
        var failed = new CountingFrame[32];
        for (var i = 0; i < failed.Length; i++)
        {
            failed[i] = CreateFrame(responses, ++id, copyLimit / failed.Length + (i == 0 ? 1 : 0));
            if (responses || i != failed.Length - 1)
                session.SendPacket(failed[i]);
        }

        var failedReceipt = responses
            ? session.FlushSendQueueAsync(token)
            : session.SendPacketAndFlushAsync(failed[^1], token);
        SharpLinkException? failure = null;
        try { await failedReceipt; }
        catch (SharpLinkException error) { failure = error; }

        await Assert.That(failure is
        {
            Code: SharpLinkErrorCode.ConnectionClosed,
            InnerException: ObjectDisposedException
        }).IsTrue();
        await Assert.That(ReferenceEquals(failure, session.PublishedFailure)).IsTrue();
        await Assert.That(failed.All(static frame => frame.ReturnCount == 1)).IsTrue();
        await Assert.That(session.QueuedSendBytes).IsEqualTo(0L);
        await Assert.That(Interlocked.Read(ref queuedBytes)).IsEqualTo(0L);
        await Assert.That(output.WriteCount).IsEqualTo(3);
        await Assert.That(ReferenceEquals(cacheField.GetValue(pump), cache)).IsTrue();
        await Assert.That(cache.All(static segment => segment.Equals(default(ReadOnlyMemory<byte>)))).IsTrue();

        async Task BatchAsync(int count, int bytes, bool copied, bool useMarker = true, bool stream = false)
        {
            var previousWrites = output.WriteCount;
            var owners = new CountingFrame[count];
            var expected = new byte[bytes];
            var offset = 0;
            for (var i = 0; i < count; i++)
            {
                var length = bytes / count + (i < bytes % count ? 1 : 0);
                var owner = owners[i] = stream
                    ? CreateStreamItem(responses, i)
                    : CreateFrame(responses, ++id, length);
                owner.WrittenSpan.CopyTo(expected.AsSpan(offset));
                offset += owner.WrittenCount;
                if (useMarker || i != count - 1)
                    session.SendPacket(owner);
            }

            var receipt = useMarker
                ? session.FlushSendQueueAsync(token).AsTask()
                : session.SendPacketAndFlushAsync(owners[^1], token).AsTask();
            if (previousWrites == 0)
            {
                try
                {
                    await Task.WhenAny(output.Entered.Task, receipt).WaitAsync(token);
                    await Assert.That(output.Entered.Task.IsCompletedSuccessfully).IsTrue();
                    await Assert.That(receipt.IsCompleted).IsFalse();
                    await Assert.That(owners.All(static frame => frame.ReturnCount == 0)).IsTrue();
                    await Assert.That(session.QueuedSendBytes).IsEqualTo((long)bytes);
                    await Assert.That(Interlocked.Read(ref queuedBytes)).IsEqualTo((long)bytes);
                }
                finally
                {
                    output.Release.TrySetResult();
                }
            }

            var actual = new byte[bytes];
            await input.ReadExactlyAsync(actual, token);
            await receipt.WaitAsync(token);
            await Assert.That(actual.AsSpan().SequenceEqual(expected)).IsTrue();
            await Assert.That(output.WriteCount).IsEqualTo(previousWrites + (copied ? 1 : 0));
            await Assert.That(owners.All(static frame => frame.ReturnCount == 1)).IsTrue();
            await Assert.That(session.QueuedSendBytes).IsEqualTo(0L);
            expectedBytes += bytes;
            await Assert.That(Interlocked.Read(ref sentBytes)).IsEqualTo(expectedBytes);
            await Assert.That(Interlocked.Read(ref queuedBytes)).IsEqualTo(0L);
        }
    }

    private static CountingFrame CreateStreamItem(bool responses, int value)
    {
        var frame = new CountingFrame();
        using (frame.BeginPacketScope(ProtocolV2FrameType.StreamData, ProtocolV2FrameFlags.None, 1))
        {
            var streamId = frame.GetSpan(sizeof(ushort));
            streamId[0] = responses ? (byte)0 : (byte)1;
            streamId[1] = 0;
            frame.Advance(sizeof(ushort));
            Int32Codec.Instance.Serialize(value, frame);
        }
        return frame;
    }

    private static CountingFrame CreateFrame(bool responses, ulong id, int length)
    {
        var frame = new CountingFrame();
        var type = responses ? ProtocolV2FrameType.Response : ProtocolV2FrameType.Request;
        using (frame.BeginPacketScope(type, ProtocolV2FrameFlags.None, id))
        {
            if (!responses)
                RpcSessionTestFixture.WriteRequestRoute(frame);
            var payload = length - frame.WrittenCount;
            frame.GetSpan(payload)[..payload].Fill((byte)id);
            frame.Advance(payload);
        }
        return frame;
    }

    private sealed class UnreadableMemoryManager : MemoryManager<byte>
    {
        internal Memory<byte> Borrow(int length) => CreateMemory(length);
        public override Span<byte> GetSpan() => throw new InvalidOperationException("Unexpected frame read.");
        public override MemoryHandle Pin(int elementIndex = 0) => throw new NotSupportedException();
        public override void Unpin() { }
        protected override void Dispose(bool disposing) { }
    }

    // The built-in plaintext transport sends vectors directly on the socket.
    // Only contiguous PipeWriter batches pass through this NetworkStream.
    private sealed class ObservedNetworkStream(Socket socket) : NetworkStream(socket, ownsSocket: false)
    {
        private int _writes;
        internal int WriteCount => Volatile.Read(ref _writes);
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _writes) == 1)
            {
                Entered.TrySetResult();
                await Release.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            await base.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
        }
    }
}
