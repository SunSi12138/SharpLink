using System.Diagnostics.Metrics;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using CountingFrame = SharpLink.UnitTests.Runtime.SendPumpPooledFlushTests.CountingFrame;

namespace SharpLink.UnitTests.Runtime;

public sealed class SocketBatchSendTests
{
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
        await BatchAsync(32, copyLimit + 1, copied: false);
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

        async Task BatchAsync(int count, int bytes, bool copied, bool useMarker = true)
        {
            var previousWrites = output.WriteCount;
            var owners = new CountingFrame[count];
            var expected = new byte[bytes];
            var offset = 0;
            for (var i = 0; i < count; i++)
            {
                var length = bytes / count + (i < bytes % count ? 1 : 0);
                var owner = owners[i] = CreateFrame(responses, ++id, length);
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
