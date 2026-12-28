using System.IO.Pipelines;
using SharpLink.Client;
using static SharpLink.UnitTests.Runtime.BackpressuredSendOwnershipTests;
using static SharpLink.UnitTests.Runtime.SendPumpPooledFlushTests;

namespace SharpLink.UnitTests.Runtime;

public sealed class SendPumpReceiptFailureTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(true, true)]
    public async Task UnreadableRequestMustReleaseItsOwnerAndFailEveryPendingRequest(
        bool throwInObserver, bool throwOnReturn)
    {
        using var context = new SharpLinkRuntimeContextBuilder()
            .Configure(options => options.PerformanceProfile = SharpLinkPerformanceProfile.LowLatency)
            .Build(includeGeneratedAssemblyCatalog: false);
        using var table = PendingRequestTableTestFixture.Create(1);
        var input = new Pipe();
        var output = new Pipe();
        var gate = new GatePipeWriter(output.Writer);
        var session = RpcSessionTestFixture.CreateSessionOverTestTransport("unreadable-request",
            input.Reader, gate, RpcSessionTestFixture.ClientOptions(context));
        var observer = new FailureObserver(throwInObserver);
        Exception? disconnected = null;
        session.OnDisconnected += error => disconnected = error;
        try
        {
            // Block the pump until the failing copy, an untouched request, and the marker are admitted.
            var sentinel = CreateFrame(true, 1);
            session.SendPacket(sentinel);
            await gate.FirstFlushEntered.Task.WaitAsync(Limit);
            const long firstId = 0x123456789abcdef;
            var first = new ThrowingCopyRequest(throwOnReturn);
            WriteRequest(first, firstId, ProtocolV2FrameFlags.HasReturn);
            session.SendPacket(first, observer);

            var operation = table.Rent<int>(out var id);
            var queued = new ThrowingCopyRequest();
            WriteRequest(queued, (ulong)id, ProtocolV2FrameFlags.HasReturn);
            var prepared = session.PrepareOutboundFrame(queued, default);
            if (!table.TryPublishRequest(id, session, prepared, false, default, table, out _, out var rejection))
            {
                if (rejection is null)
                    context.Buffers.Return(prepared);
                throw new InvalidOperationException("The queued request was not published.", rejection);
            }
            var pooled = session.RentFrameWriter();
            WriteRequest(pooled, firstId + 1, ProtocolV2FrameFlags.HasReturn);
            session.SendPacket(pooled, observer);
            var marker = session.FlushSendQueueAsync();

            gate.Release();
            var failure = await Capture(marker);
            var cleanup = await Capture(session.DisposeAsync());
            Ensure(failure is SharpLinkException { Code: SharpLinkErrorCode.ConnectionClosed } &&
                ReferenceEquals(failure.InnerException, first.CopyFailure) && ReferenceEquals(failure, disconnected),
                "the marker and disconnect must retain the original copy failure");
            Ensure(first.ReturnCount == 1 && queued.ReturnCount == 1 && sentinel.ReturnCount == 1 &&
                first.CopyAttempts == 1 && queued.CopyAttempts == 0 && session.QueuedSendBytes == 0,
                "terminal drain must return every writer and reservation without reading failed or queued memory");
            Ensure(observer.Failures is [(firstId, var firstError), (var lastId, var lastError)] &&
                lastId == firstId + 1 && ReferenceEquals(firstError, failure) && ReferenceEquals(lastError, failure),
                "custom and pooled requests must each report the correct identity and failure once");
            Ensure(table.ActiveCount == 0 && table.Count == 0, "the untouched request must release its pending slot");
            try
            {
                await operation.AsValueTask().AsTask().WaitAsync(Limit);
                throw new InvalidOperationException("The pending request unexpectedly succeeded.");
            }
            catch (Exception error) when (ReferenceEquals(error, failure)) { }
            if (throwOnReturn && throwInObserver)
            {
                Ensure(cleanup is AggregateException { InnerExceptions: [var returned, var notified] } &&
                    ReferenceEquals(returned, first.ReturnFailure) && ReferenceEquals(notified, observer.CallbackFailure),
                    "joined cleanup must preserve both the writer return and observer failures exactly once");
            }
            else
            {
                Ensure(ReferenceEquals(cleanup, first.ReturnFailure ?? observer.CallbackFailure),
                    "joined cleanup must preserve the original single failure or succeed");
            }
            session.AssertStateInvariant();
        }
        finally
        {
            gate.Release();
            _ = await Capture(session.DisposeAsync());
            await input.Writer.CompleteAsync();
            await output.Reader.CompleteAsync();
        }
    }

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
            // Only another request is a FIFO suffix of the failing owner.
            // A later response takes the higher-priority lane and is returned
            // before that boundary, so its receipt must succeed in both cases.
            var last = new CountingFrame();
            WriteRequest(last, 5);
            var suffix = Observe(session, last);
            var response = CreateFrame(false, 6);
            var priorityReceipt = Observe(session, response);
            gate.Release();
            var followingFailure = await Capture(following);
            var suffixFailure = await Capture(suffix);
            var responseFailure = await Capture(priorityReceipt);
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
            Ensure(response.ReturnCount == 1 && responseFailure is null,
                "the higher-priority response must be returned once and keep its successful receipt");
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

    private static void WriteRequest(IRpcByteBufferWriter owner, ulong id,
        ProtocolV2FrameFlags flags = ProtocolV2FrameFlags.OneWay)
    {
        using var packet = owner.BeginPacketScope(ProtocolV2FrameType.Request, flags, id);
        RpcSessionTestFixture.WriteRequestRoute(owner);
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

    private sealed class FailureObserver(bool throwOnFirst) : IRequestEmissionFailureObserver
    {
        internal Exception? CallbackFailure { get; } = throwOnFirst ? new InvalidOperationException("observer failed") : null;
        internal List<(long Id, Exception Error)> Failures { get; } = [];

        public void OnRequestEmissionFailure(long requestId, Exception exception)
        {
            Failures.Add((requestId, exception));
            if (Failures.Count == 1 && CallbackFailure is { } failure)
                throw failure;
        }
    }

    private sealed class ThrowingCopyRequest(bool throwOnReturn = false) : MemoryManager<byte>, IRpcByteBufferWriter
    {
        private readonly PooledByteBufferWriter _inner = new();
        internal IOException CopyFailure { get; } = new("request memory unavailable");
        internal Exception? ReturnFailure { get; } = throwOnReturn ? new IOException("request return failed") : null;
        internal int CopyAttempts;
        internal int ReturnCount;
        public int WrittenCount => _inner.WrittenCount;
        public ReadOnlyMemory<byte> WrittenMemory => CreateMemory(WrittenCount);
        public Span<byte> WrittenSpan => CopyAttempts == 0 ? _inner.WrittenSpan : throw CopyFailure;
        public int Capacity => _inner.Capacity;
        public void Clear() => _inner.Clear();
        public void Advance(int count) => _inner.Advance(count);
        public Span<byte> GetSpan(int sizeHint) => _inner.GetSpan(sizeHint);
        Memory<byte> IBufferWriter<byte>.GetMemory(int sizeHint) => _inner.GetMemory(sizeHint);

        public override Span<byte> GetSpan()
        {
            CopyAttempts++;
            throw CopyFailure;
        }

        public override MemoryHandle Pin(int elementIndex = 0) => throw new NotSupportedException();
        public override void Unpin() { }
        protected override void Dispose(bool disposing)
        {
            ReturnCount++;
            _inner.Dispose();
            if (ReturnFailure is { } failure)
                throw failure;
        }
    }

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
