using System.IO.Pipelines;
using System.Reflection;
using System.Threading.Channels;
using static SharpLink.UnitTests.Runtime.BackpressuredSendOwnershipTests;
using static SharpLink.UnitTests.Runtime.SendPumpPooledFlushTests;

namespace SharpLink.UnitTests.Runtime;

public sealed class SendPumpStopPublicationTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task GracefulStopFlushesFramePublishedAfterItsQueueLookedEmpty(bool progress)
    {
        await using var fixture = new Fixture();
        var frame = CreateFrame(progress, 2);
        await StopAfterEmptyPeekAsync(fixture, progress,
            () => fixture.Session.SendPacketAndFlushAsync(frame).AsTask());

        var frames = await ReadFramesAsync(fixture);
        Ensure(frames is [(ProtocolV2FrameType.Response, 1), var next] &&
            next == (progress ? (ProtocolV2FrameType.Ping, 0UL) : (ProtocolV2FrameType.Response, 2UL)),
            "the accepted frame must reach the wire once after the initial flush");
        Ensure(frame.ReturnCount == 1 && fixture.Session.QueuedSendBytes == 0,
            "the pump must return the accepted owner and release its reservation exactly once");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task StopPreservesProgressOrderAndSettlesTheFlushMarkerWithTheTransportResult(bool failFlush)
    {
        await using var fixture = new Fixture(profile: SharpLinkPerformanceProfile.Balanced);
        var session = fixture.Session;
        var request = new CountingFrame();
        using (request.BeginPacketScope(ProtocolV2FrameType.Request, ProtocolV2FrameFlags.None, 2))
        {
            request.GetSpan(ProtocolV2Constants.RequestPrefixBytes)[..ProtocolV2Constants.RequestPrefixBytes].Clear();
            request.Advance(ProtocolV2Constants.RequestPrefixBytes);
        }
        var observer = new FailureObserver();
        try
        {
            await StopAfterEmptyPeekAsync(fixture, progress: false, () =>
            {
                fixture.Output.FailOnRelease = failFlush;
                session.SendPacket(request, observer);
                session.SendWindowUpdate(7, 0, 4);
                session.SendCancelAsync(2, ProtocolV2CancelReason.UserCancellation);
                return session.FlushSendQueueAsync().AsTask();
            });
            Ensure(!failFlush && observer.Count == 0, "a successful flush must not report a request failure");
            var frames = await ReadFramesAsync(fixture);
            Ensure(frames is [
                (ProtocolV2FrameType.Response, 1),
                (ProtocolV2FrameType.WindowUpdate, 7),
                (ProtocolV2FrameType.Request, 2),
                (ProtocolV2FrameType.Cancel, 2)],
                "credit must precede the request, which must precede its cancel");
        }
        catch (SharpLinkException error) when (failFlush && error.Code == SharpLinkErrorCode.ConnectionClosed)
        {
            Ensure(fixture.Output.FailureObserved.Task.IsCompletedSuccessfully && error.InnerException is IOException &&
                observer.Count == 1 && observer.RequestId == 2 && ReferenceEquals(observer.Failure, error),
                "the failed transport flush must settle the marker and notify the queued request once");
        }
        Ensure(request.ReturnCount == 1 && session.QueuedSendBytes == 0,
            "both transport outcomes must release every reservation and return the request exactly once");
    }

    private static async Task<List<(ProtocolV2FrameType Type, ulong RequestId)>> ReadFramesAsync(Fixture fixture)
    {
        // The shared fixture exposes only IDs, which cannot distinguish a Request from its Cancel.
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var output = (Pipe)typeof(Fixture).GetField("_output", flags)!.GetValue(fixture)!;
        var read = await output.Reader.ReadAsync().AsTask().WaitAsync(Limit);
        try
        {
            var remaining = read.Buffer;
            var limits = fixture.Session.RuntimeContext.Protocol;
            var frames = new List<(ProtocolV2FrameType, ulong)>();
            while (ProtocolV2FrameParser.TryReadFrame(ref remaining, limits, out var header, out _))
                frames.Add((header.Type, header.RequestId));
            Ensure(remaining.IsEmpty, "the stopped pump must not leave a partial frame");
            return frames;
        }
        finally
        {
            output.Reader.AdvanceTo(read.Buffer.End);
        }
    }

    private static async Task StopAfterEmptyPeekAsync(Fixture fixture, bool progress, Func<Task> publish)
    {
        var session = fixture.Session;
        var first = session.SendPacketAndFlushAsync(fixture.Frame(1, 8)).AsTask();
        await fixture.Output.FirstFlushEntered.Task.WaitAsync(Limit);

        // Install the probe while the only reader is suspended in the first transport flush.
        // Keep the actual channel and writer. The first empty peek takes its snapshot, then
        // a producer publishes and BeginShutdown closes both writers before that peek returns.
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var pump = typeof(RpcSession).GetField("_pump", flags)!.GetValue(session)!;
        var execution = (Task)pump.GetType().GetProperty("Execution", flags)!.GetValue(pump)!;
        var field = pump.GetType().GetField(progress ? "_progressQueue" : "_normalQueue", flags)!;
        var channel = (Channel<OwnedFrame>)field.GetValue(pump)!;
        Task? receipt = null;
        field.SetValue(pump, new ProbeChannel(channel, () =>
        {
            receipt = publish();
            session.BeginShutdown();
        }));
        fixture.Output.Release();
        await first.WaitAsync(Limit);
        await execution.WaitAsync(Limit);
        await (receipt ?? throw new InvalidOperationException("the empty peek was not reached")).WaitAsync(Limit);
    }

    private sealed class ProbeChannel : Channel<OwnedFrame>
    {
        internal ProbeChannel(Channel<OwnedFrame> channel, Action onEmpty)
        {
            Reader = new ProbeReader(channel.Reader, onEmpty);
            Writer = channel.Writer;
        }
    }

    private sealed class ProbeReader(ChannelReader<OwnedFrame> inner, Action onEmpty) : ChannelReader<OwnedFrame>
    {
        private bool _fired;

        public override bool TryPeek(out OwnedFrame item)
        {
            var ready = inner.TryPeek(out item);
            if (!ready && !_fired)
            {
                _fired = true;
                onEmpty();
            }
            return ready;
        }

        public override bool TryRead(out OwnedFrame item) => inner.TryRead(out item);
        public override ValueTask<bool> WaitToReadAsync(CancellationToken cancellationToken = default)
            => inner.WaitToReadAsync(cancellationToken);
    }

    private sealed class FailureObserver : IRequestEmissionFailureObserver
    {
        internal int Count;
        internal long RequestId;
        internal Exception? Failure;

        public void OnRequestEmissionFailure(long requestId, Exception exception)
        {
            Count++;
            RequestId = requestId;
            Failure = exception;
        }
    }

    private static void Ensure(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
