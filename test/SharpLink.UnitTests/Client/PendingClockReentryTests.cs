using System.Buffers.Binary;
using System.IO.Pipelines;
using SharpLink.Client;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.UnitTests.Client;

// Hold the global pending pool quiet so cancellation can immediately rent
// the exact same object on the GetTimestamp thread.
[NotInParallel]
public sealed class PendingClockReentryTests
{
    [Test]
    [Arguments("publish")]
    [Arguments("response")]
    [Arguments("complete")]
    [Arguments("transport")]
    [Arguments("start")]
    [Arguments("progress")]
    public async Task ClockCancellationCannotTransferDecisionToNextCall(string path)
    {
        var input = new Pipe();
        var output = new Pipe();
        await using var session = RpcSessionTestFixture.CreateSessionOverTestTransport(
            "clock-reentry", input.Reader, output.Writer, RpcSessionTestFixture.ClientOptions());
        var clock = new ReentrantClock();
        using var table = PendingRequestTableTestFixture.Create(1, timeProvider: clock);
        using var cancellation = new CancellationTokenSource();
        var deadline = RpcDeadline.Create(TimeSpan.FromHours(1), clock);
        var first = table.Rent(Int32Codec.Instance, PendingCallKind.ClientStreaming,
            deadline, cancellation.Token, out var id);
        var original = PendingRequestTableTestFixture.CaptureSinglePendingCall(table);
        var producer = table.RetainInputProducer(id) ?? throw new InvalidOperationException("Missing producer");
        RpcRequestOperation<int>? next = null;
        long nextId = 0;
        var accepted = false;
        try
        {
            if (path != "publish" && !Publish(session, table, id))
                throw new InvalidOperationException("Initial frame rejected");
            if (path == "progress" && !table.TryStartInputProducer(id, producer))
                throw new InvalidOperationException("Producer did not start");
            clock.OnSample = () =>
            {
                cancellation.Cancel();
                next = table.Rent(Int32Codec.Instance, PendingCallKind.ClientStreaming,
                    default, default, out nextId);
                if (nextId == id || !ReferenceEquals(original, PendingRequestTableTestFixture.CaptureSinglePendingCall(table)))
                    throw new InvalidOperationException("Clock did not reuse the original pending object");
            };

            var payload = new ReadOnlySequence<byte>(new byte[sizeof(int)]);
            switch (path)
            {
                case "publish": accepted = Publish(session, table, id); break;
                case "response": accepted = table.Dispatch(id, ref payload); break;
                case "complete": accepted = table.TryComplete(id, PendingCallCompletionReason.SendFailure); break;
                case "transport":
                    ((IRequestEmissionFailureObserver)table).OnRequestEmissionFailure(id, new IOException());
                    break;
                case "start": accepted = table.TryStartInputProducer(id, producer); break;
                case "progress": accepted = table.TryAcceptProducerProgress(id, deadline); break;
                default: throw new ArgumentOutOfRangeException(nameof(path));
            }
        }
        finally { table.ReleaseInputProducer(producer); }

        if (next is null)
            throw new InvalidOperationException("Clock was not sampled");
        await ExpectCancellation(first, cancellation.Token);
        if (accepted || !table.Contains(nextId) || table.ActiveCount != 1)
            throw new InvalidOperationException($"STALE_CLOCK_DECISION_{path}");
        var replacement = table.RetainInputProducer(nextId) ?? throw new InvalidOperationException("Missing replacement");
        try
        {
            if (replacement.RequestPublished || replacement.Started || replacement.ProducerToken.IsCancellationRequested)
                throw new InvalidOperationException($"STALE_CLOCK_PRODUCER_{path}");
        }
        finally { table.ReleaseInputProducer(replacement); }
        if (!table.TryComplete(nextId, PendingCallCompletionReason.UserCancellation) ||
            table.ActiveCount != 0 || table.ActiveInputProducerCount != 0)
            throw new InvalidOperationException("Replacement did not release independently");
        await ExpectCancellation(next, default);
        await session.FlushSendQueueAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        await input.Writer.CompleteAsync();
        await output.Reader.CompleteAsync();
    }

    private static bool Publish(RpcSession session, PendingRequestTable table, long id)
    {
        var writer = session.RentFrameWriter();
        using (writer.BeginPacketScope(ProtocolV2FrameType.Request, ProtocolV2FrameFlags.Cancellable, (ulong)id))
        {
            var prefix = writer.GetSpan(ProtocolV2Constants.RequestPrefixBytes);
            BinaryPrimitives.WriteInt64LittleEndian(prefix, 1);
            BinaryPrimitives.WriteInt64LittleEndian(prefix[8..], 1);
            writer.Advance(ProtocolV2Constants.RequestPrefixBytes);
        }
        var frame = session.PrepareOutboundFrame(writer, default);
        if (table.TryPublishRequest(id, session, frame, false, default, table, out _, out var rejection))
            return true;
        if (rejection is not null)
            throw rejection;
        session.RuntimeContext.Buffers.Return(frame);
        return false;
    }

    private static async Task ExpectCancellation(RpcRequestOperation<int> operation, CancellationToken token)
    {
        try { await operation.AsValueTask().AsTask().WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (OperationCanceledException exception) when (exception.CancellationToken == token) { return; }
        throw new InvalidOperationException("Expected the original cancellation");
    }

    private sealed class ReentrantClock : TimeProvider
    {
        internal Action? OnSample;

        public override long GetTimestamp()
        {
            Interlocked.Exchange(ref OnSample, null)?.Invoke();
            return 0;
        }
    }
}
