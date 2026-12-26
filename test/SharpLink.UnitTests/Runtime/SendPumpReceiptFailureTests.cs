using System.IO.Pipelines;
using SharpLink.Client;
using static SharpLink.UnitTests.Runtime.BackpressuredSendOwnershipTests;
using static SharpLink.UnitTests.Runtime.SendPumpPooledFlushTests;

namespace SharpLink.UnitTests.Runtime;

public sealed class SendPumpReceiptFailureTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task LateDeadlineCleanupMustNotReplayReturnedOwnersOrLoseReceipts(bool failWriter)
    {
        using var context = new SharpLinkRuntimeContextBuilder()
            .ConfigureBufferPool(options => options.MaxPooledWriters = 1)
            .Build(includeGeneratedAssemblyCatalog: false);
        var input = new Pipe();
        var output = new Pipe();
        var gate = new GatePipeWriter(output.Writer);
        var session = RpcSessionTestFixture.CreateSessionOverTestTransport("receipt-cleanup",
            input.Reader, gate, RpcSessionTestFixture.ClientOptions(context));
        var clock = new ReentrantClock(context.Buffers);
        using var waiter = new PlainOneWayDeadlineWaiter(clock);
        try
        {
            // Hold the only reader so the following normal frames share one successful flush.
            var sentinel = CreateFrame(true, 1);
            session.SendPacket(sentinel);
            await gate.FirstFlushEntered.Task.WaitAsync(Limit);
            var original = context.Buffers.Rent();
            WriteRequest(original, 2);
            session.SendPacket(original);

            var timed = new CountingFrame();
            WriteRequest(timed, 3);
            Ensure(waiter.TryReserve(RpcDeadline.Create(TimeSpan.FromSeconds(5), clock)), "reserve the deadline slot");
            var prepared = session.PrepareOutboundFrame(timed, default);
            if (!session.TryEnqueuePreparedFrame(prepared, true, default, null, out _, out var error,
                    directCompletion: waiter))
                throw error!;

            // Consume the real deadline while transport is blocked. Closing the waiter
            // defers timer disposal until the pump returns the physical receipt.
            var wait = waiter.WaitForAcceptedFrameAsync();
            clock.Advance(TimeSpan.FromSeconds(5));
            Ensure(wait.IsCompleted, "the logical deadline must precede the physical flush");
            try
            {
                await wait;
                throw new InvalidOperationException("the held OneWay should have timed out");
            }
            catch (TimeoutException) { }
            waiter.Dispose();
            Ensure(clock.Disposals == 0, "the reserved timer must remain owned by the pump");

            var boundary = new ReturnGateWriter(throwOnReturn: failWriter);
            boundary.ReleaseReturn();
            WriteRequest(boundary, 4);
            var following = Observe(session, boundary);
            var last = CreateFrame(false, 5);
            var suffix = Observe(session, last);
            gate.Release();
            var followingFailure = await Capture(following);
            var suffixFailure = await Capture(suffix);
            var cleanup = await Capture(session.DisposeAsync());

            var next = clock.NextLease;
            Ensure(clock.Disposals == 1 && ReferenceEquals(original, next),
                "timer disposal must rent the exact writer released earlier in this batch");
            Ensure(context.Buffers.CountRetainedCopiesForTests(original) == 0 &&
                next!.WrittenCount == 1 && next.WrittenSpan[0] == 0x5a,
                $"terminal cleanup reclaimed a new lease through the old frame, queued={session.QueuedSendBytes}, " +
                $"returns={timed.ReturnCount}/{boundary.ReturnCount}/{last.ReturnCount}");
            Ensure(session.QueuedSendBytes == 0 && sentinel.ReturnCount == 1 && timed.ReturnCount == 1 &&
                boundary.ReturnCount == 1 && last.ReturnCount == 1,
                "settled owners and queue credits must never be replayed");
            Ensure(followingFailure is null, "a failed earlier receipt must not suppress a flushed receipt");
            Ensure(failWriter ? suffixFailure is SharpLinkException { Code: SharpLinkErrorCode.ConnectionClosed }
                              : suffixFailure is null,
                "only the untouched suffix belongs to terminal cleanup");
            Ensure(Contains(cleanup, clock.Failure) && (!failWriter || Contains(cleanup, boundary.ReturnFailure!)),
                "disposal must report both the original timer and any writer cleanup failure");
        }
        finally
        {
            gate.Release();
            _ = await Capture(session.DisposeAsync());
            if (clock.NextLease is { } lease)
                context.Buffers.Return(lease);
            await input.Writer.CompleteAsync();
            await output.Reader.CompleteAsync();
        }
    }

    private static void WriteRequest(IRpcByteBufferWriter owner, ulong id)
    {
        using var packet = owner.BeginPacketScope(ProtocolV2FrameType.Request, ProtocolV2FrameFlags.OneWay, id);
        owner.GetSpan(ProtocolV2Constants.RequestPrefixBytes)[..ProtocolV2Constants.RequestPrefixBytes].Clear();
        owner.Advance(ProtocolV2Constants.RequestPrefixBytes);
    }

    private static ValueTask Observe(RpcSession session, IRpcByteBufferWriter owner)
    {
        var prepared = session.PrepareOutboundFrame(owner, default);
        if (!session.TryEnqueuePreparedFrame(prepared, true, default, null, out var emission, out var rejection))
            throw rejection!;
        return emission;
    }

    private static async Task<Exception?> Capture(ValueTask operation)
    {
        try { await operation.AsTask().WaitAsync(Limit); return null; }
        catch (Exception error) when (error is not TimeoutException) { return error; }
    }

    private static bool Contains(Exception? error, Exception expected) =>
        ReferenceEquals(error, expected) || error is AggregateException aggregate &&
        aggregate.Flatten().InnerExceptions.Contains(expected);

    private sealed class ReentrantClock(SharpLinkBufferWriterPool pool) : TimeProvider
    {
        private readonly ManualTimeProvider _time = new();
        internal Exception Failure { get; } = new InvalidOperationException("deadline timer disposal failed");
        internal IRpcByteBufferWriter? NextLease;
        internal int Disposals;

        public override long TimestampFrequency => _time.TimestampFrequency;
        public override long GetTimestamp() => _time.GetTimestamp();
        internal void Advance(TimeSpan amount) => _time.Advance(amount);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
            => new FaultTimer(this, _time.CreateTimer(callback, state, dueTime, period));

        private void OnDispose()
        {
            Disposals++;
            NextLease = pool.Rent();
            NextLease.GetSpan(1)[0] = 0x5a;
            NextLease.Advance(1);
            throw Failure;
        }

        private sealed class FaultTimer(ReentrantClock clock, ITimer timer) : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => timer.Change(dueTime, period);

            public void Dispose()
            {
                timer.Dispose();
                clock.OnDispose();
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    private static void Ensure(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
