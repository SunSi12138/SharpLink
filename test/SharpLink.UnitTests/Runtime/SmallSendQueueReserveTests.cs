using System.Buffers.Binary;
using System.IO.Pipelines;
using FrameType = SharpLink.Abstractions.ProtocolV2FrameType;
using GatePipeWriter = SharpLink.UnitTests.Runtime.BackpressuredSendOwnershipTests.GatePipeWriter;

namespace SharpLink.UnitTests.Runtime;

public sealed class SmallSendQueueReserveTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task WaitingCreditReturnsItsWriterOnceOnStopOrTimeout(bool timeout)
    {
        var clock = new ManualTimeProvider();
        await using var fixture = new Fixture(42, peer: false, clock);
        var session = fixture.Session;
        session.SendPacket(fixture.Frame(FrameType.Request, 1, 64));
        await fixture.Gate.FirstFlushEntered.Task.WaitAsync(Bound);
        var update = new SendPumpPooledFlushTests.CountingFrame();
        using (update.BeginPacketScope(FrameType.WindowUpdate, ProtocolV2FrameFlags.None, 1))
            ProtocolV2PayloadCodec.WriteWindowUpdate(update, new ProtocolV2WindowUpdate(0, 4));
        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.OnDisconnected += _ => disconnected.TrySetResult();
        session.SendStreamControl(update, FrameType.WindowUpdate);
        var drain = session.CaptureBackpressuredSendDrain();
        Require(!drain.IsCompleted && session.IsConnected && update.ReturnCount == 0);
        if (timeout)
        {
            clock.Advance(TimeSpan.FromSeconds(30));
            await disconnected.Task.WaitAsync(Bound);
        }
        await session.DisposeAsync().AsTask().WaitAsync(Bound);
        await drain.WaitAsync(Bound);
        Require(update.ReturnCount == 1 && session.QueuedSendBytes == 0 && clock.ActiveTimerCount == 0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ShorterCancelCannotPassWaitingWindowUpdate(bool peer)
    {
        // The first refund admits a 24-byte Ping, leaving 18 bytes. A Cancel
        // fits immediately while the earlier 22-byte credit still cannot.
        await using var fixture = new Fixture(42, peer);
        var session = fixture.Session;
        session.SendPacket(fixture.Frame(FrameType.Request, 1, 64));
        await fixture.Gate.FirstFlushEntered.Task.WaitAsync(Bound);
        var ping = session.SendPingWithBackpressureAsync().AsTask();
        session.SendWindowUpdate(1, 0, 4);
        var cancel = session.EnqueueCancel(1, ProtocolV2CancelReason.ConsumerAbandoned);
        Require(cancel is { IsCompleted: false } && session.IsConnected && session.QueuedSendBytes == 64);
        fixture.Gate.Release();
        await Task.WhenAll(ping, cancel!).WaitAsync(Bound);
        await session.FlushSendQueueAsync().AsTask().WaitAsync(Bound);
        Require(session.IsConnected && session.QueuedSendBytes == 0);
        Require(await fixture.ReadAsync() is [FrameType.Request, FrameType.Ping, FrameType.WindowUpdate, FrameType.Cancel]);
    }

    [Test]
    [Arguments(256, false, 32)]
    [Arguments(256, true, 64)]
    [Arguments(1024, false, 128)]
    [Arguments(1024, true, 256)]
    [Arguments(16384, false, 2048)]
    [Arguments(16384, true, 4096)]
    [Arguments(32767, false, 4095)]
    [Arguments(32767, true, 4096)]
    [Arguments(32768, false, 4096)]
    [Arguments(32768, true, 4096)]
    public async Task FullOrdinaryBudgetStillAdmitsReplyAndWindowUpdate(int bytes, bool peer, int reserve)
    {
        await using var fixture = new Fixture(bytes, peer);
        var session = fixture.Session;
        var normal = bytes - 2 * reserve;
        session.SendPacket(fixture.Frame(FrameType.Request, 1, 32));
        await fixture.Gate.FirstFlushEntered.Task.WaitAsync(Bound);

        session.SendPacket(fixture.Frame(FrameType.StreamData, 1, normal - 64));
        session.SendPacket(fixture.Frame(FrameType.StreamComplete, 1, 32));
        Require(session.QueuedSendBytes == normal);
        fixture.Reject(FrameType.Request, 32);
        fixture.Reject(FrameType.StreamData, 32);
        fixture.Reject(FrameType.Response, reserve + 1);
        Require(session.QueuedSendBytes == normal);

        session.SendPacket(fixture.Frame(FrameType.Response, 3, reserve));
        fixture.Reject(FrameType.Response, 32);
        Require(session.QueuedSendBytes == bytes - reserve);
        session.SendWindowUpdate(5, 1, 32);
        Require(session.QueuedSendBytes == bytes - reserve + ProtocolV3Constants.HeaderBytes + sizeof(ushort) + sizeof(uint));

        var fence = session.FlushSendQueueAsync().AsTask();
        Require(!fence.IsCompleted);
        fixture.Gate.Release();
        await fence.WaitAsync(Bound);
        Require(session.QueuedSendBytes == 0 && session.IsConnected);
        var sent = await fixture.ReadAsync();
        Require(sent is [FrameType.Request, FrameType.WindowUpdate, FrameType.Response,
            FrameType.StreamData, FrameType.StreamComplete]);
    }

    [Test]
    [Arguments(1, false)]
    [Arguments(240, false)]
    [Arguments(255, false)]
    [Arguments(256, false)]
    [Arguments(16384, false)]
    [Arguments(16384, true)]
    [Arguments(32767, false)]
    [Arguments(32767, true)]
    [Arguments(32768, false)]
    [Arguments(32768, true)]
    public async Task OnlySmallQueuesCanAdmitAnOversizedApplicationFrameWhenEmpty(int bytes, bool peer)
    {
        await using var fixture = new Fixture(bytes, peer);
        var session = fixture.Session;
        var size = bytes + 32;
        if (bytes == 32768)
        {
            // At this boundary even one byte past a lane is impossible. A
            // waiting publisher must receive a rejection without a capacity pulse.
            fixture.Reject(FrameType.Request, bytes - 8192 + 1);
            fixture.Reject(FrameType.Response, bytes - 4096 + 1);
            try
            {
                await session.SendPacketWithBackpressureAsync(fixture.Frame(FrameType.StreamData, 1, size))
                    .AsTask().WaitAsync(Bound);
                throw new InvalidOperationException("An impossible publication succeeded.");
            }
            catch (SharpLinkException error) when (Full(error)) { }
            Require(session.QueuedSendBytes == 0 && session.CaptureBackpressuredSendDrain().IsCompleted);
            return;
        }

        session.SendPacket(fixture.Frame(FrameType.Request, 1, size));
        await fixture.Gate.FirstFlushEntered.Task.WaitAsync(Bound);
        Require(session.QueuedSendBytes == size);
        fixture.Reject(FrameType.Response, 32);
        var second = session.SendPacketAndFlushAsync(fixture.Frame(FrameType.Response, 3, size)).AsTask();
        Require(!second.IsCompleted && session.QueuedSendBytes == size);
        fixture.Gate.Release();
        await second.WaitAsync(Bound);
        Require(session.QueuedSendBytes == 0 && session.IsConnected);
        Require(await fixture.ReadAsync() is [FrameType.Request, FrameType.Response]);
    }

    [Test]
    [Arguments(240)]
    [Arguments(255)]
    public async Task TinyOrdinaryQueueRetainsFullPacking(int bytes)
    {
        await using var fixture = new Fixture(bytes, peer: false);
        fixture.Session.SendPacket(fixture.Frame(FrameType.Request, 1, 80));
        await fixture.Gate.FirstFlushEntered.Task.WaitAsync(Bound);
        fixture.Session.SendPacket(fixture.Frame(FrameType.StreamData, 1, 80));
        fixture.Session.SendPacket(fixture.Frame(FrameType.Response, 3, bytes - 160));
        Require(fixture.Session.QueuedSendBytes == bytes);
        fixture.Reject(FrameType.Request, 32);
        fixture.Gate.Release();
        await fixture.Session.FlushSendQueueAsync().AsTask().WaitAsync(Bound);
        Require(fixture.Session.QueuedSendBytes == 0);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly Pipe _output = new(new PipeOptions(pauseWriterThreshold: 1024 * 1024,
            resumeWriterThreshold: 512 * 1024));
        private readonly SharpLinkRuntimeContext _context;
        private readonly ReversePeerTransport? _reverse;
        internal RpcSession Session { get; }
        internal GatePipeWriter Gate { get; }

        internal Fixture(int bytes, bool peer, TimeProvider? clock = null)
        {
            _context = new SharpLinkRuntimeContextBuilder().UseTimeProvider(clock ?? TimeProvider.System).Configure(options =>
            {
                options.PerformanceProfile = SharpLinkPerformanceProfile.LowLatency;
                options.FlowControl.MaxSendQueueBytes = bytes;
            }).Build(includeGeneratedAssemblyCatalog: false);
            Gate = new GatePipeWriter(_output.Writer);
            Session = RpcSessionTestFixture.CreateSessionOverTestTransport("reserve", PipeReader.Create(Stream.Null),
                Gate, RpcSessionTestFixture.ClientOptions(_context), completeHandshake: false);
            if (peer)
            {
                Session.OfferPeerRpc([]);
                RpcSessionTestFixture.CompleteHandshake(Session, ProtocolV2Capabilities.PeerBidirectionalRpc);
                _reverse = Session.OpenReverseTransport();
            }
            else
                RpcSessionTestFixture.CompleteHandshake(Session);
        }

        internal IRpcByteBufferWriter Frame(FrameType type, ulong id, int size)
        {
            var frame = _context.Buffers.Rent();
            using (frame.BeginPacketScope(type, ProtocolV2FrameFlags.None, id))
            {
                var payload = size - ProtocolV3Constants.HeaderBytes;
                frame.GetSpan(payload)[..payload].Clear();
                frame.Advance(payload);
            }
            return frame;
        }

        internal void Reject(FrameType type, int size)
        {
            try { Session.SendPacket(Frame(type, 7, size)); }
            catch (SharpLinkException error) when (Full(error)) { return; }
            throw new InvalidOperationException($"The {type} lane exceeded its capacity.");
        }

        internal async Task<List<FrameType>> ReadAsync()
        {
            var read = await _output.Reader.ReadAsync().AsTask().WaitAsync(Bound);
            var bytes = read.Buffer.ToArray();
            _output.Reader.AdvanceTo(read.Buffer.End);
            var frames = new List<FrameType>();
            for (var i = 0; i < bytes.Length;)
            {
                frames.Add((FrameType)bytes[i + 1]);
                i += ProtocolV3Constants.HeaderBytes + BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(i + 4));
            }
            return frames;
        }

        public async ValueTask DisposeAsync()
        {
            Gate.Release();
            if (_reverse is not null)
                await _reverse.DisposeAsync();
            await Session.DisposeAsync();
            await _output.Reader.CompleteAsync();
            _context.Dispose();
        }
    }

    private static bool Full(SharpLinkException error)
        => error is
        {
            Code: SharpLinkErrorCode.ResourceExhausted,
            DetailCode: SharpLinkErrorDetails.ResourceExhausted.SendQueueCapacity
        };

    private static void Require(bool condition,
        [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(condition))] string? message = null)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
