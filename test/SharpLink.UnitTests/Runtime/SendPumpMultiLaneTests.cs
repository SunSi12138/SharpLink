using System.Buffers.Binary;
using System.IO.Pipelines;
using System.Net;
using FrameType = SharpLink.Abstractions.ProtocolV2FrameType;
using Lane = SharpLink.Abstractions.RpcFramePriority;
using static SharpLink.UnitTests.Runtime.SendPumpPooledFlushTests;

namespace SharpLink.UnitTests.Runtime;

public sealed class SendPumpMultiLaneTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    [Test]
    public async Task ConsecutiveWholeFramesMustKeepTheirLaneAndDependencyOrder()
    {
        var transport = new DualTransport(Lane.BulkStream);
        await using var session = new RpcSession(transport, RpcSessionTestFixture.ClientOptions());
        RpcSessionTestFixture.CompleteHandshake(session, ProtocolV2Capabilities.FlowControl);
        try
        {
            // Hold the first progress drain after it has finished dequeuing.
            // The credit published below must then be drained by the Cancel itself.
            var first = session.SendPacketAndFlushAsync(CreateFrame(true, 0)).AsTask();
            await transport.FirstEntered.Task.WaitAsync(Limit);
            // Conflicting wire hints must never override the scheduling
            // priority captured by the pump for dependency-sensitive frames.
            var request = Request(3);
            request.WrittenSpan[3] = (byte)Lane.BulkStream;
            session.SendPacket(request);
            session.SendWindowUpdate(7, 0, 4);
            session.SendCancelAsync(3, ProtocolV2CancelReason.UserCancellation);
            session.SendPacket(Request(5));
            var data = StreamFrame(FrameType.StreamData, 5);
            var end = StreamFrame(FrameType.StreamComplete, 5);
            end.WrittenSpan[3] = (byte)Lane.Control;
            session.SendPacket(data);
            session.SendPacket(end);
            session.SendPacket(CreateFrame(false, 2));
            session.SendPacket(CreateFrame(false, 4));
            var fence = session.FlushSendQueueAsync().AsTask();

            transport.FirstResult.SetResult(default);
            await first.WaitAsync(Limit);
            await transport.HeldEntered.Task.WaitAsync(Limit);
            Ensure(!fence.IsCompleted && data.ReturnCount == 0 && end.ReturnCount == 0 &&
                session.QueuedSendBytes == data.WrittenCount + end.WrittenCount,
                "the final vector must retain both owners and the flush fence");
            Ensure(transport.Borrowed.Span is [ { IsEmpty: false }, { IsEmpty: false } ],
                "the descriptors must remain readable through the physical flush");
            transport.HeldResult.SetResult(default);
            await fence.WaitAsync(Limit);
            await session.FlushSendQueueAsync().AsTask().WaitAsync(Limit);
            Ensure(transport.Submissions is [
                (Lane.Control, 1), (Lane.UnaryResponse, 2), (Lane.Request, 1),
                (Lane.Control, 1), (Lane.Control, 1), (Lane.Request, 1), (Lane.BulkStream, 2)],
                "each consecutive run and credit barrier must have its own flush, without empty writes");
            Ensure(transport.Frames is [
                (FrameType.Ping, 0), (FrameType.Response, 2), (FrameType.Response, 4),
                (FrameType.Request, 3), (FrameType.WindowUpdate, 7), (FrameType.Cancel, 3),
                (FrameType.Request, 5), (FrameType.StreamData, 5), (FrameType.StreamComplete, 5)],
                "a cancel must follow its request and prior credit, and stream EOF must follow the data");
            Ensure(data.ReturnCount == 1 && end.ReturnCount == 1 && session.QueuedSendBytes == 0,
                "the fence must join the last physical write");
            transport.AssertDescriptorsCleared();
        }
        finally
        {
            transport.Release();
        }
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    public async Task FailedRunKeepsFlushedReceiptsAndDrainsTheDequeuedNextOwner(
        bool canceled, bool completed)
    {
        var transport = new LaneTransport(Lane.Request);
        await using var session = new RpcSession(transport, RpcSessionTestFixture.ClientOptions());
        RpcSessionTestFixture.CompleteHandshake(session);
        try
        {
            var first = session.SendPacketAndFlushAsync(CreateFrame(true, 0)).AsTask();
            await transport.FirstEntered.Task.WaitAsync(Limit);
            var response = CreateFrame(false, 2);
            var a = Request(3);
            var b = Request(5);
            var next = StreamFrame(FrameType.StreamData, 5);
            var tail = StreamFrame(FrameType.StreamComplete, 5);
            var prefix = Observe(session, response);
            var receipts = new[] { Observe(session, a), Observe(session, b),
                Observe(session, next), Observe(session, tail), session.FlushSendQueueAsync().AsTask() };
            var remaining = a.WrittenCount + b.WrittenCount + next.WrittenCount + tail.WrittenCount;
            transport.FirstResult.SetResult(default);
            await first.WaitAsync(Limit);
            await transport.HeldEntered.Task.WaitAsync(Limit);
            await prefix.WaitAsync(Limit);
            Ensure(response.ReturnCount == 1 && session.QueuedSendBytes == remaining,
                "only the already flushed prefix can release its byte budget");
            Ensure(a.ReturnCount == 0 && b.ReturnCount == 0 && next.ReturnCount == 0 && tail.ReturnCount == 0 &&
                Array.TrueForAll(receipts, receipt => !receipt.IsCompleted),
                "all remaining owners and receipts must remain outstanding during a physical write");

            var cause = new IOException("lane write failed");
            if (canceled || completed)
                transport.HeldResult.SetResult(new FlushResult(canceled, completed));
            else
                transport.HeldResult.SetException(cause);

            SharpLinkException? terminal = null;
            foreach (var receipt in receipts)
            {
                try
                {
                    await receipt.WaitAsync(Limit);
                    throw new InvalidOperationException("a failed or unsent frame reported a successful flush");
                }
                catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.ConnectionClosed)
                {
                    terminal ??= error;
                    Ensure(ReferenceEquals(error, terminal), "every failed receipt must observe the pump fault");
                }
            }
            Ensure(canceled || completed || ReferenceEquals(terminal?.InnerException, cause),
                "the original write failure must remain observable");
            Ensure(transport.Submissions is [(Lane.Control, 1), (Lane.UnaryResponse, 1), (Lane.Request, 2)],
                "neither the failed run nor its suffix may be sent again");
            Ensure(response.ReturnCount == 1 && a.ReturnCount == 1 && b.ReturnCount == 1 &&
                next.ReturnCount == 1 && tail.ReturnCount == 1 && session.QueuedSendBytes == 0,
                "the failed vector, the next dequeued owner, and the queued tail must each return once");
            transport.AssertDescriptorsCleared();
        }
        finally
        {
            transport.Release();
        }
    }

    private static Task Observe(RpcSession session, CountingFrame owner)
    {
        var prepared = session.PrepareOutboundFrame(owner, default);
        if (!session.TryEnqueuePreparedFrame(prepared, true, default, null, out var emission, out var rejection))
            throw rejection!;
        return emission.AsTask();
    }

    private static CountingFrame Request(ulong id)
    {
        var frame = new CountingFrame();
        using (frame.BeginPacketScope(FrameType.Request, ProtocolV2FrameFlags.Cancellable, id))
            RpcSessionTestFixture.WriteRequestRoute(frame);
        return frame;
    }

    private static CountingFrame StreamFrame(FrameType type, ulong id)
    {
        var frame = new CountingFrame();
        using (frame.BeginPacketScope(type, ProtocolV2FrameFlags.None, id))
        {
            var length = type == FrameType.StreamData ? 3 : 2;
            frame.GetSpan(length)[..length].Clear();
            frame.Advance(length);
        }
        return frame;
    }

    private static void Ensure(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private sealed class DualTransport(Lane held) : LaneTransport(held), IVectoredWriteTransport
    {
        public ValueTask<FlushResult> WriteVectoredAsync(
            ReadOnlyMemory<ReadOnlyMemory<byte>> segments, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("the generic vector path lost lane information");
    }

    private class LaneTransport(Lane held) : ITransportConnection, IMultiLaneTransport
    {
        private readonly Pipe _input = new();
        private readonly Pipe _output = new();
        public string Id => "lane-test";
        public PipeReader Input => _input.Reader;
        public PipeWriter Output => _output.Writer;
        public EndPoint? LocalEndPoint => null;
        public EndPoint? RemoteEndPoint => null;
        internal List<(Lane, int)> Submissions { get; } = [];
        internal List<(FrameType, ulong)> Frames { get; } = [];
        internal ReadOnlyMemory<ReadOnlyMemory<byte>> Borrowed { get; private set; }
        internal TaskCompletionSource FirstEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource HeldEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<FlushResult> FirstResult { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<FlushResult> HeldResult { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask<FlushResult> WriteLaneAsync(
            Lane priority, ReadOnlyMemory<byte> frame, CancellationToken cancellationToken = default)
        {
            Record(frame.Span);
            return Submit(priority, 1);
        }

        public ValueTask<FlushResult> WriteLaneVectoredAsync(
            Lane priority, ReadOnlyMemory<ReadOnlyMemory<byte>> segments, CancellationToken cancellationToken = default)
        {
            Ensure(segments.Length > 1, "a single frame must use the scalar API");
            foreach (var frame in segments.Span)
                Record(frame.Span);
            if (priority == held)
                Borrowed = segments;
            return Submit(priority, segments.Length);
        }

        private void Record(ReadOnlySpan<byte> frame)
        {
            Ensure(frame.Length >= ProtocolV3Constants.HeaderBytes &&
                BinaryPrimitives.ReadInt32LittleEndian(frame[4..]) == frame.Length - ProtocolV3Constants.HeaderBytes,
                "a lane segment must contain exactly one complete frame");
            Frames.Add(((FrameType)frame[1], BinaryPrimitives.ReadUInt64LittleEndian(frame[8..])));
        }

        private ValueTask<FlushResult> Submit(Lane priority, int count)
        {
            Submissions.Add((priority, count));
            if (Submissions.Count == 1)
            {
                FirstEntered.SetResult();
                return new(FirstResult.Task);
            }
            if (priority == held)
            {
                HeldEntered.SetResult();
                return new(HeldResult.Task);
            }
            return ValueTask.FromResult(default(FlushResult));
        }

        internal void AssertDescriptorsCleared()
            => Ensure(Borrowed.Span is [ { IsEmpty: true }, { IsEmpty: true } ],
                "the reusable vector must not retain returned frame buffers");

        internal void Release()
        {
            FirstResult.TrySetResult(default);
            HeldResult.TrySetResult(default);
        }

        public async ValueTask DisposeAsync()
        {
            await _input.Reader.CompleteAsync();
            await _input.Writer.CompleteAsync();
            await _output.Reader.CompleteAsync();
            await _output.Writer.CompleteAsync();
        }
    }
}
