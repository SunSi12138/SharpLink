using System.Diagnostics.Metrics;
using System.IO.Pipelines;
using System.Linq;
using System.Net;
using System.Reflection;

namespace SharpLink.UnitTests.Runtime;

public sealed class VectoredSendTests
{
    [Test]
    public async Task SingleFrameAndGatherHonorPipeOwnershipAndPreserveSocketOrder()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var listener = new SocketServerTransportListener(new IPEndPoint(IPAddress.Loopback, 0));
        await using var factory = new SocketClientTransportFactory(listener.LocalEndPoint!);
        await using var client = await factory.ConnectAsync(timeout.Token);
        await using var server = await listener.AcceptAsync(timeout.Token);
        var sender = (SocketTransportConnection)client;
        var payload = new byte[] { 0xff, 2, 3, 0xff }.AsMemory(1, 2);
        var cancelled = new CancellationToken(canceled: true);
        try
        {
            await sender.WriteFrameAsync(payload, cancelled);
            throw new Exception("A pre-cancelled frame must not reach the socket.");
        }
        catch (OperationCanceledException error) when (error.CancellationToken == cancelled) { }

        sender.Output.GetMemory(1).Span[0] = 1;
        sender.Output.Advance(1);
        await Assert.That(sender.Output.UnflushedBytes).IsEqualTo(1L);
        try
        {
            await sender.WriteFrameAsync(payload, timeout.Token);
            throw new Exception("Buffered pipe output must be flushed before the direct frame.");
        }
        catch (InvalidOperationException) { }

        await sender.Output.FlushAsync(timeout.Token);
        await sender.WriteFrameAsync(payload, timeout.Token);
        ReadOnlyMemory<byte>[] slices = [new byte[] { 4 }, new byte[] { 5 }];
        await sender.WriteVectoredAsync(slices, timeout.Token);
        await sender.WriteFrameAsync(new byte[] { 6 }, timeout.Token);
        var result = await server.Input.ReadAtLeastAsync(6, timeout.Token);
        try
        {
            await Assert.That(result.Buffer.ToArray().SequenceEqual(new byte[] { 1, 2, 3, 4, 5, 6 })).IsTrue();
        }
        finally
        {
            server.Input.AdvanceTo(result.Buffer.End);
        }
    }

    [Test]
    public async Task SocketPartialWritesAdvanceAcrossSlicesAndEmptySegments()
    {
        ReadOnlyMemory<byte>[] segments = [new byte[10].AsMemory(3, 5), default, new byte[7], new byte[3]];
        var index = 0;
        var offset = 0;
        SocketTransportConnection.Advance(segments, ref index, ref offset, 2);
        await Assert.That((index, offset)).IsEqualTo((0, 2));
        SocketTransportConnection.Advance(segments, ref index, ref offset, 8);
        await Assert.That((index, offset)).IsEqualTo((2, 5));
        SocketTransportConnection.Advance(segments, ref index, ref offset, 5);
        await Assert.That((index, offset)).IsEqualTo((segments.Length, 0));
    }

    [Test]
    public async Task PlainSocketFactoriesWriteAcrossTheNativeVectorLimitInBothDirections()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var listener = new SocketServerTransportListener(new IPEndPoint(IPAddress.Loopback, 0));
        await using var factory = new SocketClientTransportFactory(listener.LocalEndPoint!);
        await using var client = await factory.ConnectAsync(timeout.Token);
        await using var server = await listener.AcceptAsync(timeout.Token);
        var segments = new ReadOnlyMemory<byte>[40];
        for (var i = 0; i < segments.Length; i++)
            segments[i] = new byte[] { 255, (byte)i, 254 }.AsMemory(1, 1);

        await VerifyAsync(client, server);
        await VerifyAsync(server, client);

        async Task VerifyAsync(ITransportConnection sender, ITransportConnection receiver)
        {
            var transport = (IVectoredWriteTransport)sender;
            var flush = await transport.WriteVectoredAsync(segments, timeout.Token);
            await Assert.That(flush.IsCompleted || flush.IsCanceled).IsFalse();
            var read = await receiver.Input.ReadAtLeastAsync(segments.Length, timeout.Token);
            try
            {
                var bytes = read.Buffer.ToArray();
                await Assert.That(bytes.Length).IsEqualTo(segments.Length);
                for (var i = 0; i < bytes.Length; i++)
                    await Assert.That(bytes[i]).IsEqualTo((byte)i);
            }
            finally
            {
                receiver.Input.AdvanceTo(read.Buffer.End);
            }
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task SegmentCacheDropsEveryReferenceOnlyAfterTransportSettles(bool fail)
    {
        var limit = TimeSpan.FromSeconds(10);
        var transport = new SuspendedTransport();
        await using var session = new RpcSession(transport, RpcSessionTestFixture.ServerOptions());
        RpcSessionTestFixture.CompleteHandshake(session);
        var writer = session.RuntimeContext.Buffers.Rent();
        using (writer.BeginPacketScope(ProtocolV2FrameType.Response, ProtocolV2FrameFlags.None, 1))
            writer.Write(new byte[] { 42 });
        var receipt = session.SendPacketAndFlushAsync(writer).AsTask();
        try
        {
            await transport.Entered.Task.WaitAsync(limit);
            await Assert.That(transport.Borrowed.Span[0].Span[^1]).IsEqualTo((byte)42);
            await Assert.That(receipt.IsCompleted).IsFalse();
        }
        finally
        {
            if (fail)
                transport.Result.TrySetException(new IOException("Test write failure."));
            else
                transport.Result.TrySetResult(new FlushResult(false, false));
        }

        try
        {
            await receipt.WaitAsync(limit);
            await Assert.That(fail).IsFalse();
        }
        catch (SharpLinkException) when (fail)
        {
        }

        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var pump = typeof(RpcSession).GetField("_pump", flags)!.GetValue(session)!;
        var cache = (ReadOnlyMemory<byte>[])pump.GetType().GetField("_vectoredSegments", flags)!.GetValue(pump)!;
        await Assert.That(cache.All(static segment => segment.Equals(default(ReadOnlyMemory<byte>)))).IsTrue();
        await Assert.That(session.QueuedSendBytes).IsEqualTo(0L);
    }

    [Test]
    [NotInParallel]
    public async Task ForwardingAReverseResponseCountsOnlyItsPhysicalBytes()
    {
        var limit = TimeSpan.FromSeconds(10);
        var transport = new SuspendedTransport();
        await using var physical = new RpcSession(transport, RpcSessionTestFixture.ClientOptions());
        RpcSessionTestFixture.CompleteHandshake(physical);
        await using var reverse = new RpcSession(new ReversePeerTransport(physical), RpcSessionTestFixture.ServerOptions());
        RpcSessionTestFixture.CompleteHandshake(reverse);

        long bytes = 0;
        using var meter = new MeterListener();
        meter.InstrumentPublished = (instrument, listener) =>
        {
            if (ReferenceEquals(instrument.Meter, SharpLinkTelemetry.Meter) &&
                instrument.Name == "sharplink.transport.bytes.sent")
                listener.EnableMeasurementEvents(instrument);
        };
        meter.SetMeasurementEventCallback<long>((_, count, _, _) => Interlocked.Add(ref bytes, count));
        meter.Start();

        var writer = reverse.RuntimeContext.Buffers.Rent();
        using (writer.BeginPacketScope(ProtocolV2FrameType.Response, ProtocolV2FrameFlags.None, 2))
            writer.Write(new byte[] { 42 });
        var receipt = reverse.SendPacketAndFlushAsync(writer).AsTask();
        try
        {
            await transport.Entered.Task.WaitAsync(limit);
            await Assert.That(transport.Borrowed.Length).IsEqualTo(1);
            var length = transport.Borrowed.Span[0].Length;
            await Assert.That(length).IsEqualTo(ProtocolV3Constants.HeaderBytes + 1);
            await Assert.That(Interlocked.Read(ref bytes)).IsEqualTo((long)length);
        }
        finally
        {
            transport.Result.TrySetResult(new FlushResult(false, false));
        }
        await receipt.WaitAsync(limit);
        await Assert.That(Interlocked.Read(ref bytes)).IsEqualTo((long)ProtocolV3Constants.HeaderBytes + 1);
    }

    [Test]
    public async Task SmallBatchKeepsOriginalSegmentsAndExcludesMarkerOnCustomVectoredTransport()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var context = new SharpLinkRuntimeContextBuilder().UseTimeProvider(new ManualTimeProvider())
            .Build(includeGeneratedAssemblyCatalog: false);
        var policy = new RpcSessionFlushOptions(1024 * 1024, TimeSpan.FromSeconds(30));
        var transport = new SuspendedTransport();
        await using var session = new RpcSession(transport, RpcSessionTestFixture.ServerOptions(context, policy));
        RpcSessionTestFixture.CompleteHandshake(session);
        var first = SendPumpPooledFlushTests.CreateFrame(progress: false, requestId: 1);
        var second = SendPumpPooledFlushTests.CreateFrame(progress: false, requestId: 2);
        var firstMemory = first.WrittenMemory;
        var secondMemory = second.WrittenMemory;

        session.SendPacket(first);
        session.SendPacket(second);
        var receipt = session.FlushSendQueueAsync(timeout.Token).AsTask();
        try
        {
            await Task.WhenAny(transport.Entered.Task, receipt).WaitAsync(timeout.Token);
            await Assert.That(transport.Entered.Task.IsCompletedSuccessfully).IsTrue();
            await Assert.That(receipt.IsCompleted).IsFalse();
            await Assert.That(transport.Borrowed.Length).IsEqualTo(2);
            await Assert.That(transport.Borrowed.Span[0].Equals(firstMemory)).IsTrue();
            await Assert.That(transport.Borrowed.Span[1].Equals(secondMemory)).IsTrue();
            await Assert.That((first.ReturnCount, second.ReturnCount)).IsEqualTo((0, 0));
            await Assert.That(session.QueuedSendBytes).IsEqualTo((long)firstMemory.Length + secondMemory.Length);
        }
        finally
        {
            transport.Result.TrySetResult(new FlushResult(false, false));
        }

        await receipt.WaitAsync(timeout.Token);
        await Assert.That((first.ReturnCount, second.ReturnCount)).IsEqualTo((1, 1));
        await Assert.That(session.QueuedSendBytes).IsEqualTo(0L);
    }

    private sealed class SuspendedTransport : ITransportConnection, IVectoredWriteTransport
    {
        private readonly Pipe _input = new();
        private readonly Pipe _output = new();
        public string Id => "suspended-vectors";
        public PipeReader Input => _input.Reader;
        public PipeWriter Output => _output.Writer;
        public EndPoint? LocalEndPoint => null;
        public EndPoint? RemoteEndPoint => null;
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<FlushResult> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal ReadOnlyMemory<ReadOnlyMemory<byte>> Borrowed { get; private set; }

        public ValueTask<FlushResult> WriteVectoredAsync(
            ReadOnlyMemory<ReadOnlyMemory<byte>> segments, CancellationToken cancellationToken = default)
        {
            Borrowed = segments;
            Entered.TrySetResult();
            return new ValueTask<FlushResult>(Result.Task);
        }

        public async ValueTask DisposeAsync()
        {
            await _input.Writer.CompleteAsync();
            await _input.Reader.CompleteAsync();
            await _output.Writer.CompleteAsync();
            await _output.Reader.CompleteAsync();
        }
    }
}
