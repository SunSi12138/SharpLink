using System.Buffers.Binary;
using System.IO.Pipelines;
using System.Linq;

namespace SharpLink.UnitTests.Runtime;

/// <summary>
/// The request's wire TimeBudget is produced exactly once by the caller that builds the frame.
/// The send pump copies frames verbatim: it does not re-sample, re-stamp, compact, or locally
/// expire deadline-bearing requests. End-to-end expiry is enforced by the caller's pending
/// deadline and by the remote cancellation path, not by the local send queue.
/// </summary>
public class SendPumpTimeBudgetPublicationTests
{
    [Test]
    public async Task TimedRequestShouldReachTheTransportVerbatim()
    {
        var clock = new ManualTimeProvider();
        var input = new Pipe();
        var output = new Pipe();
        var advancingWriter = new ControlledPipeWriter(output.Writer, clock);
        using var context = new SharpLinkRuntimeContextBuilder()
            .UseTimeProvider(clock)
            .Build(includeGeneratedAssemblyCatalog: false);
        var session = RpcSessionTestFixture.CreateSessionOverTestTransport(
            "time-budget-verbatim",
            input.Reader,
            advancingWriter,
            RpcSessionTestFixture.ClientOptions(context));
        var budget = TimeSpan.FromSeconds(7);
        var frame = CreateTimedRequestFrame(budget);

        try
        {
            // Local buffer acquisition and copy still consume wall-clock time. That delay is no
            // longer folded into the wire budget: the producer stamped it before the pump ran.
            advancingWriter.AdvanceClockOnNextBufferRequest(TimeSpan.FromSeconds(3));
            session.SendPacket(frame);

            var read = await output.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
            var bytes = read.Buffer.ToArray();
            output.Reader.AdvanceTo(read.Buffer.End);

            Ensure(ReadPublishedBudget(bytes) == budget.Ticks,
                "the pump must publish the producer-stamped wire budget unchanged");
        }
        finally
        {
            await session.DisposeAsync();
            await output.Reader.CompleteAsync();
            await input.Writer.CompleteAsync();
        }
    }

    [Test]
    public async Task TimedRequestShouldFollowTheConfiguredBatchLatency()
    {
        var clock = new ManualTimeProvider();
        var maxLatency = TimeSpan.FromSeconds(30);
        var provider = new SendPumpTests.TimerArmObservingTimeProvider(clock, maxLatency);
        var input = new Pipe();
        var output = new Pipe();
        using var context = new SharpLinkRuntimeContextBuilder()
            .UseTimeProvider(provider)
            .Build(includeGeneratedAssemblyCatalog: false);
        var session = RpcSessionTestFixture.CreateSessionOverTestTransport(
            "time-budget-batch-boundary",
            input.Reader,
            output.Writer,
            RpcSessionTestFixture.ClientOptions(
                context,
                new RpcSessionFlushOptions(1024 * 1024, maxLatency)));
        var budget = TimeSpan.FromMinutes(1);
        var frame = CreateTimedRequestFrame(budget);

        try
        {
            var pendingRead = output.Reader.ReadAsync().AsTask();
            session.SendPacket(frame);

            // A deadline no longer bypasses the configured batch latency: the pump treats every
            // frame the same and publishes at the batch boundary. The budget the caller stamped
            // is what the peer sees, so the wait is deducted end to end by the peer's own clock.
            await provider.ExpectedTimerArmed.WaitAsync(TimeSpan.FromSeconds(10));
            Ensure(clock.EarliestTimerTimestamp == maxLatency.Ticks,
                "the timed request must arm the configured batch latency");
            clock.Advance(maxLatency - TimeSpan.FromTicks(1));
            Ensure(!pendingRead.IsCompleted && session.QueuedSendBytes > 0,
                "a quiet queue must still hold the timed request one tick before the boundary");
            clock.Advance(TimeSpan.FromTicks(1));
            var read = await pendingRead.WaitAsync(TimeSpan.FromSeconds(2));
            var bytes = read.Buffer.ToArray();
            output.Reader.AdvanceTo(read.Buffer.End);
            Ensure(ReadPublishedBudget(bytes) == budget.Ticks,
                "the batch boundary must not rewrite the caller's wire budget");
        }
        finally
        {
            await session.DisposeAsync();
            await output.Reader.CompleteAsync();
            await input.Writer.CompleteAsync();
        }
    }

    [Test]
    public async Task ExpiredTimedRequestsShouldStillBePublishedInOrder()
    {
        var clock = new ManualTimeProvider();
        var input = new Pipe();
        var output = new Pipe();
        using var context = new SharpLinkRuntimeContextBuilder()
            .UseTimeProvider(clock)
            .Build(includeGeneratedAssemblyCatalog: false);
        var controlledWriter = new ControlledPipeWriter(output.Writer, clock);
        controlledWriter.HoldNextFlush();
        var session = RpcSessionTestFixture.CreateSessionOverTestTransport(
            "time-budget-no-local-expiry",
            input.Reader,
            controlledWriter,
            RpcSessionTestFixture.ClientOptions(context));
        var observer = new RecordingFailureObserver();
        var owners = new List<PooledByteBufferWriter>();
        var expiredBudget = TimeSpan.Zero;
        var freshBudget = TimeSpan.FromSeconds(10);

        try
        {
            // The first request is already past its deadline when it enters the queue. The local
            // pump must not drop it: the caller's pending deadline (or the peer) owns that outcome.
            owners.Add(CreateRequestFrame(1, expiredBudget));
            owners.Add(CreateRequestFrame(2, null));
            owners.Add(CreateRequestFrame(3, freshBudget));
            // One shared deadline covers staged arrival, the complete read and physical pump cleanup.
            var expectedBytes = owners.Sum(static owner => owner.WrittenCount);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            var firstRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            session.SendPacket(owners[0], observer);
            var publication = ReadAllAsync(output.Reader, expectedBytes, firstRead, deadline.Token);
            await firstRead.Task.WaitAsync(deadline.Token);
            await controlledWriter.FlushPublished.WaitAsync(deadline.Token);
            Ensure(session.QueuedSendBytes > 0,
                "readable bytes precede the pump's frame-owner and reservation return");
            Console.WriteLine($"firstReadCompleted={publication.IsCompleted}; queuedWhileFlushHeld={session.QueuedSendBytes}; expectedBytes={expectedBytes}");
            session.SendPacket(owners[1]);
            session.SendPacket(owners[2]);
            // Data visibility is not an owner-return fence. The existing empty flush marker
            // completes only after all preceding frame owners and reservations were returned.
            var released = session.FlushSendQueueAsync(deadline.Token).AsTask();
            controlledWriter.ReleaseFlush();
            await Task.WhenAll(publication, released).WaitAsync(deadline.Token);
            var bytes = await publication;
            if (output.Reader.TryRead(out var trailing))
            {
                var trailingBytes = trailing.Buffer.Length;
                output.Reader.AdvanceTo(trailing.Buffer.End);
                Ensure(trailingBytes == 0, "the completed publication must not leave extra frame bytes unread");
            }
            var requestIds = new List<long>();
            var offset = 0;
            var bounds = new List<long?>();
            while (offset < bytes.Length)
            {
                var requestId = BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(offset + 7, sizeof(long)));
                var timed = (((ProtocolV2FrameFlags)bytes[offset + 6]) & ProtocolV2FrameFlags.HasTimeBudget) != 0;
                requestIds.Add(requestId);
                bounds.Add(timed
                    ? BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(
                        offset + ProtocolV2Constants.HeaderBytes + ProtocolV2Constants.RequestPrefixBytes,
                        sizeof(long)))
                    : null);
                offset += ProtocolV2Constants.HeaderBytes + ProtocolV2Constants.RequestPrefixBytes +
                    (timed ? sizeof(long) : 0);
            }

            Ensure(requestIds.SequenceEqual([1L, 2L, 3L]),
                "every queued request must be published in order, including an already-expired one");
            Ensure(bounds[0] == expiredBudget.Ticks && bounds[1] is null && bounds[2] == freshBudget.Ticks,
                "the pump must publish each caller-stamped budget unchanged");
            Ensure(offset == bytes.Length, "publication must preserve exact frame boundaries");
            Ensure(observer.RequestIds.Count == 0,
                "the local pump must not report emission-time deadline failures");
            Ensure(session.QueuedSendBytes == 0,
                "publication must return every frame owner and reservation");
        }
        finally
        {
            controlledWriter.ReleaseFlush();
            await session.DisposeAsync();
            await output.Reader.CompleteAsync();
            await input.Writer.CompleteAsync();
        }
    }

    private static async Task<byte[]> ReadAllAsync(
        PipeReader reader, int expectedBytes, TaskCompletionSource firstRead, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        while (buffer.Length < expectedBytes)
        {
            var read = await reader.ReadAsync(cancellationToken);
            buffer.Write(read.Buffer.ToArray());
            reader.AdvanceTo(read.Buffer.End);
            firstRead.TrySetResult();
            if (read.IsCompleted && buffer.Length < expectedBytes)
                throw new EndOfStreamException("The transport completed before all queued frames arrived.");
        }
        return buffer.ToArray();
    }

    private static long ReadPublishedBudget(byte[] bytes)
        => BinaryPrimitives.ReadInt64LittleEndian(
            bytes.AsSpan(
                ProtocolV2Constants.HeaderBytes + ProtocolV2Constants.RequestPrefixBytes,
                sizeof(long)));

    private sealed class RecordingFailureObserver : IRequestEmissionFailureObserver
    {
        internal List<long> RequestIds { get; } = [];
        public void OnRequestEmissionFailure(long requestId, Exception exception) => RequestIds.Add(requestId);
    }

    private static PooledByteBufferWriter CreateTimedRequestFrame(TimeSpan budget)
        => CreateRequestFrame(1, budget);

    private static PooledByteBufferWriter CreateRequestFrame(long requestId, TimeSpan? budget)
    {
        var frame = new PooledByteBufferWriter();
        var token = ProtocolV2FrameWriter.BeginFrame(
            frame,
            ProtocolV2FrameType.Request,
            budget.HasValue ? ProtocolV2FrameFlags.HasTimeBudget : ProtocolV2FrameFlags.None,
            unchecked((ulong)requestId));
        frame.Advance(ProtocolV2Constants.RequestPrefixBytes);
        if (budget.HasValue)
        {
            var budgetSpan = frame.GetSpan(sizeof(long));
            BinaryPrimitives.WriteInt64LittleEndian(budgetSpan, budget.Value.Ticks);
            frame.Advance(sizeof(long));
        }
        ProtocolV2FrameWriter.EndFrame(frame, token);
        return frame;
    }

    private static void Ensure(bool condition, string message)
    {
        if (!condition)
            throw new Exception(message);
    }

    private sealed class ControlledPipeWriter(
        PipeWriter inner,
        ManualTimeProvider clock) : PipeWriter
    {
        private long _advanceTicks;
        private int _armed;
        private int _holdFlush;
        private readonly TaskCompletionSource _flushPublished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _releaseFlush = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal Task FlushPublished => _flushPublished.Task;
        internal void HoldNextFlush() => Volatile.Write(ref _holdFlush, 1);
        internal void ReleaseFlush() => _releaseFlush.TrySetResult();

        internal void AdvanceClockOnNextBufferRequest(TimeSpan delay)
        {
            _advanceTicks = delay.Ticks;
            Volatile.Write(ref _armed, 1);
        }

        public override void Advance(int bytes) => inner.Advance(bytes);

        public override void CancelPendingFlush() => inner.CancelPendingFlush();

        public override void Complete(Exception? exception = null) => inner.Complete(exception);

        public override ValueTask CompleteAsync(Exception? exception = null)
            => inner.CompleteAsync(exception);

        public override async ValueTask<FlushResult> FlushAsync(
            CancellationToken cancellationToken = default)
        {
            var result = await inner.FlushAsync(cancellationToken);
            if (Interlocked.Exchange(ref _holdFlush, 0) != 0)
            {
                _flushPublished.TrySetResult();
                await _releaseFlush.Task.WaitAsync(cancellationToken);
            }
            return result;
        }

        public override Memory<byte> GetMemory(int sizeHint = 0)
        {
            AdvanceClockIfArmed();
            return inner.GetMemory(sizeHint);
        }

        public override Span<byte> GetSpan(int sizeHint = 0)
        {
            AdvanceClockIfArmed();
            return inner.GetSpan(sizeHint);
        }

        private void AdvanceClockIfArmed()
        {
            if (Interlocked.Exchange(ref _armed, 0) == 0)
                return;
            clock.AdvanceWithoutRunningTimers(TimeSpan.FromTicks(_advanceTicks));
        }
    }
}
