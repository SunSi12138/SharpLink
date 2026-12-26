using System.IO.Pipelines;
using System.Threading.Tasks.Sources;

namespace SharpLink.UnitTests.Runtime;

public class SendPumpPooledFlushTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task PendingFlushShouldConsumeEachSourceOnceBeforeReusingThePump(
        bool progress,
        bool asynchronousContinuations)
    {
        using var context = CreateContext();
        var input = new Pipe();
        var output = new ControlledFlushWriter(asynchronousContinuations);
        var session = CreateSession(context, input, output);
        try
        {
            for (var index = 1; index <= 32; index++)
            {
                output.Arm();
                var frame = CreateFrame(progress, (ulong)index);
                var bytes = frame.WrittenCount;
                var sent = session.SendPacketAndFlushAsync(frame).AsTask();

                // OnCompleted, rather than entering FlushAsync, proves the source was
                // pending when the flush helper awaited it. LowLatency progress also
                // exercises DrainProgressQueueAsync; its own suspension is timing-dependent.
                await output.Registered.WaitAsync(Timeout);
                Ensure(!sent.IsCompleted && frame.ReturnCount == 0 &&
                       session.QueuedSendBytes == bytes,
                    "the pending transport must retain both the frame and its queue credit");

                output.Succeed();
                await sent.WaitAsync(Timeout);
                Ensure(output.GetResultCount == index && output.FlushCount == index &&
                       frame.ReturnCount == 1 && session.QueuedSendBytes == 0,
                    "each pending flush must consume its source and release its owner exactly once");
                Ensure(session.IsConnected, "successful reuse must leave the session connected");
            }
        }
        finally
        {
            output.Abort();
            await session.DisposeAsync().AsTask().WaitAsync(Timeout);
            await input.Writer.CompleteAsync();
        }
    }

    [Test]
    [Arguments(false, "fault")]
    [Arguments(true, "fault")]
    [Arguments(false, "canceled-result")]
    [Arguments(true, "canceled-result")]
    [Arguments(false, "completed-result")]
    [Arguments(true, "completed-result")]
    [Arguments(false, "session-cancellation")]
    [Arguments(true, "session-cancellation")]
    public async Task FailedPendingFlushShouldDrainInFlightAndQueuedOwnersOnce(
        bool progress,
        string outcome)
    {
        using var context = CreateContext();
        var input = new Pipe();
        var output = new ControlledFlushWriter(asynchronousContinuations: true);
        var session = CreateSession(context, input, output);
        Task? disposing = null;
        try
        {
            output.Arm();
            var first = CreateFrame(progress, 1);
            var second = CreateFrame(progress, 2);
            var expectedBytes = first.WrittenCount + second.WrittenCount;
            var firstSent = session.SendPacketAndFlushAsync(first).AsTask();
            await output.Registered.WaitAsync(Timeout);
            var secondSent = session.SendPacketAndFlushAsync(second).AsTask();
            Ensure(first.ReturnCount == 0 && second.ReturnCount == 0 &&
                   session.QueuedSendBytes == expectedBytes,
                "in-flight and queued owners must remain live while the transport is pending");

            switch (outcome)
            {
                case "fault":
                    output.Fail(new IOException("pending send-pump flush failed"));
                    break;
                case "canceled-result":
                    output.CompleteFlush(new FlushResult(isCanceled: true, isCompleted: false));
                    break;
                case "completed-result":
                    output.CompleteFlush(new FlushResult(isCanceled: false, isCompleted: true));
                    break;
                case "session-cancellation":
                    disposing = session.DisposeAsync().AsTask();
                    Ensure(output.FlushCancellation.IsCancellationRequested && !disposing.IsCompleted &&
                           first.ReturnCount == 0 && second.ReturnCount == 0,
                        "logical cancellation must not release a transport await that has not exited");
                    output.Fail(new OperationCanceledException(output.FlushCancellation));
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(outcome));
            }

            await ExpectConnectionClosedAsync(firstSent);
            await ExpectConnectionClosedAsync(secondSent);
            await (disposing ?? session.DisposeAsync().AsTask()).WaitAsync(Timeout);
            Ensure(output.GetResultCount == 1 && output.FlushCount == 1,
                "terminal cleanup must consume the failed source once without flushing queued frames");
            Ensure(first.ReturnCount == 1 && second.ReturnCount == 1 && session.QueuedSendBytes == 0,
                "terminal cleanup must release every owner and queue credit exactly once");
        }
        finally
        {
            output.Abort();
            await session.DisposeAsync().AsTask().WaitAsync(Timeout);
            await input.Writer.CompleteAsync();
        }
    }

    [Test]
    public async Task CanceledFlushWaitShouldSurviveLateTransportFailureAndReusePoolCleanly()
    {
        using var context = CreateContext();
        var input = new Pipe();
        var output = new ControlledFlushWriter(asynchronousContinuations: true);
        var session = CreateSession(context, input, output);
        try
        {
            output.Arm();
            var first = CreateFrame(progress: false, 10);
            var firstSent = session.SendPacketAndFlushAsync(first).AsTask();
            await output.Registered.WaitAsync(Timeout);
            output.Succeed();
            await firstSent.WaitAsync(Timeout);
            Ensure(first.ReturnCount == 1 && session.QueuedSendBytes == 0,
                "first flush should populate the pooled flush completion cache");

            output.Arm();
            var second = CreateFrame(progress: false, 11);
            using var callerCancel = new CancellationTokenSource();
            var secondSent = session.SendPacketAndFlushAsync(second, callerCancel.Token).AsTask();
            await output.Registered.WaitAsync(Timeout);
            callerCancel.Cancel();
            try
            {
                await secondSent.WaitAsync(Timeout);
                throw new Exception("canceled flush wait must throw OperationCanceledException");
            }
            catch (OperationCanceledException) { }

            Ensure(second.ReturnCount == 0 && session.QueuedSendBytes == second.WrittenCount,
                "canceling the caller wait must leave the in-flight frame owned by the pump");
            output.Fail(new IOException("late failure after caller canceled flush wait"));

            await session.DisposeAsync().AsTask().WaitAsync(Timeout);
            Ensure(second.ReturnCount == 1 && session.QueuedSendBytes == 0,
                "late transport failure must still drain the frame once after caller cancellation");
            Ensure(await SendPumpUnobservedTaskTests.CountUnobservedFlushFaultsAsync() == 0,
                "abandoned pooled flush completion must not produce unobserved task exceptions");
        }
        finally
        {
            output.Abort();
            await session.DisposeAsync().AsTask().WaitAsync(Timeout);
            await input.Writer.CompleteAsync();
        }
    }

    [Test]
    public async Task RetiredPooledFlushCompletionShouldNotCancelSubsequentLeaseWhenLateCancelRuns()
    {
        using var context = CreateContext();
        var input = new Pipe();
        var output = new ControlledFlushWriter(asynchronousContinuations: true);
        var session = CreateSession(context, input, output);
        using var cancelEntered = new ManualResetEventSlim();
        using var allowCancelToContinue = new ManualResetEventSlim();
        Task? cancelTask = null;
        try
        {
            // Prime one completion in the session cache so we can observe the exact instance.
            output.Arm();
            var prime = CreateFrame(progress: false, 100);
            var primeSent = session.SendPacketAndFlushAsync(prime).AsTask();
            await output.Registered.WaitAsync(Timeout);
            output.Succeed();
            await primeSent.WaitAsync(Timeout);

            var cachedField = typeof(RpcSession).GetField(
                "_cachedFlushCompletion",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                ?? throw new Exception("cannot find cached flush completion");
            var leaseA = (PooledFlushCompletion?)cachedField.GetValue(session)
                ?? throw new Exception("expected primed pooled flush completion");
            leaseA.BeforeCancelGateForTests = () =>
            {
                cancelEntered.Set();
                if (!allowCancelToContinue.Wait(Timeout))
                    throw new TimeoutException("Lease A cancellation barrier timed out instead of being released.");
            };

            // Lease A: register cancelable token, start cancel callback and pause it BEFORE _gate.
            output.Arm();
            var frameA = CreateFrame(progress: false, 101);
            using var ctsA = new CancellationTokenSource();
            var sentA = session.SendPacketAndFlushAsync(frameA, ctsA.Token).AsTask();
            await output.Registered.WaitAsync(Timeout);

            cancelTask = Task.Run(() => ctsA.Cancel());
            Ensure(cancelEntered.Wait(Timeout), "Lease A cancellation callback must enter before flush completes");

            // Physical flush wins before Cancel acquires _gate; Unregister() returns false -> leaseA retires.
            output.Succeed();
            await sentA.WaitAsync(Timeout);
            Ensure(leaseA.IsRetiredForTests,
                "completion whose Unregister() observed an in-flight cancel callback must retire");
            Ensure(!ReferenceEquals(cachedField.GetValue(session), leaseA),
                "retired completion must not be returned to the session cache");

            // Lease B: starts with CancellationToken.None while Lease A's cancel callback is still paused.
            output.Arm();
            var frameB = CreateFrame(progress: false, 102);
            var sentB = session.SendPacketAndFlushAsync(frameB, CancellationToken.None).AsTask();
            await output.Registered.WaitAsync(Timeout);
            Ensure(!cancelTask.IsCompleted,
                "Lease A's cancel callback must still be blocked at the barrier while Lease B is active");

            // Release Lease A's late cancellation callback; it must NOT disturb Lease B.
            allowCancelToContinue.Set();
            await cancelTask.WaitAsync(Timeout);
            Ensure(!sentB.IsCompleted, "Lease A's late cancel callback must not complete or cancel Lease B");

            output.Succeed();
            await sentB.WaitAsync(Timeout);
            Ensure(frameA.ReturnCount == 1 && frameB.ReturnCount == 1 && session.QueuedSendBytes == 0,
                "both leases must finish and return frames cleanly");
        }
        finally
        {
            allowCancelToContinue.Set();
            try
            {
                if (cancelTask is not null)
                    await cancelTask.WaitAsync(Timeout);
            }
            finally
            {
                output.Abort();
                await session.DisposeAsync().AsTask().WaitAsync(Timeout);
                await input.Writer.CompleteAsync();
            }
        }
    }

    [Test]
    public async Task FlushSendQueueAsyncShouldReturnFaultedValueTaskWhenBufferPoolIsDisposed()
    {
        using var context = CreateContext();
        var input = new Pipe();
        var output = new Pipe();
        var session = CreateSession(context, input, output.Writer);
        try
        {
            context.Buffers.Dispose();
            var flushTask = session.FlushSendQueueAsync(CancellationToken.None);
            Ensure(flushTask.IsFaulted,
                "FlushSendQueueAsync must return a faulted ValueTask instead of throwing synchronously");
            var threw = false;
            try
            {
                await flushTask;
            }
            catch (ObjectDisposedException)
            {
                threw = true;
            }
            Ensure(threw, "awaiting the faulted FlushSendQueueAsync ValueTask must observe ObjectDisposedException");
        }
        finally
        {
            await session.DisposeAsync().AsTask().WaitAsync(Timeout);
            await input.Writer.CompleteAsync();
            await output.Writer.CompleteAsync();
            await output.Reader.CompleteAsync();
        }
    }

    private static SharpLinkRuntimeContext CreateContext()
        => new SharpLinkRuntimeContextBuilder()
            .Configure(static options => options.PerformanceProfile = SharpLinkPerformanceProfile.LowLatency)
            .Build(includeGeneratedAssemblyCatalog: false);

    private static RpcSession CreateSession(
        SharpLinkRuntimeContext context,
        Pipe input,
        PipeWriter output)
        => RpcSessionTestFixture.CreateSessionOverTestTransport(
            "pooled-pending-flush",
            input.Reader,
            output,
            RpcSessionTestFixture.ClientOptions(context));

    internal static CountingFrame CreateFrame(bool progress, ulong requestId)
    {
        var frame = new CountingFrame();
        using (frame.BeginPacketScope(
                   progress ? ProtocolV2FrameType.Ping : ProtocolV2FrameType.Response,
                   ProtocolV2FrameFlags.None,
                   progress ? 0 : requestId))
        {
            frame.GetSpan(8)[..8].Clear();
            frame.Advance(8);
        }
        return frame;
    }

    private static async Task ExpectConnectionClosedAsync(Task send)
    {
        try
        {
            await send.WaitAsync(Timeout);
        }
        catch (SharpLinkException exception) when (exception.Code == SharpLinkErrorCode.ConnectionClosed)
        {
            return;
        }
        throw new Exception("the pending and queued sends must both observe connection closure");
    }

    private static void Ensure(bool condition, string message)
    {
        if (!condition)
            throw new Exception(message);
    }

    internal sealed class CountingFrame : IRpcByteBufferWriter
    {
        private readonly PooledByteBufferWriter _inner = new();
        private int _returnCount;

        internal int ReturnCount => Volatile.Read(ref _returnCount);
        public int WrittenCount => _inner.WrittenCount;
        public ReadOnlyMemory<byte> WrittenMemory => _inner.WrittenMemory;
        public Span<byte> WrittenSpan => _inner.WrittenSpan;
        public int Capacity => _inner.Capacity;
        public void Clear() => _inner.Clear();
        public void Advance(int count) => _inner.Advance(count);
        public Memory<byte> GetMemory(int sizeHint = 0) => _inner.GetMemory(sizeHint);
        public Span<byte> GetSpan(int sizeHint = 0) => _inner.GetSpan(sizeHint);

        public void Dispose()
        {
            Interlocked.Increment(ref _returnCount);
            _inner.Dispose();
        }
    }

    internal sealed class ControlledFlushWriter : PipeWriter, IValueTaskSource<FlushResult>
    {
        private readonly byte[] _buffer = new byte[4096];
        private ManualResetValueTaskSourceCore<FlushResult> _source;
        private TaskCompletionSource _registered = null!;
        private int _completed = 1;
        private int _flushCount;
        private int _getResultCount;

        internal ControlledFlushWriter(bool asynchronousContinuations)
            => _source.RunContinuationsAsynchronously = asynchronousContinuations;

        internal Task Registered => _registered.Task;
        internal int FlushCount => Volatile.Read(ref _flushCount);
        internal int GetResultCount => Volatile.Read(ref _getResultCount);
        internal CancellationToken FlushCancellation { get; private set; }

        internal void Arm()
        {
            _source.Reset();
            _registered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref _completed, 0);
        }

        internal void Succeed()
            => CompleteFlush(new FlushResult(isCanceled: false, isCompleted: false));

        internal void CompleteFlush(FlushResult result)
        {
            Ensure(Interlocked.Exchange(ref _completed, 1) == 0,
                "the test must publish only one terminal result per source");
            _source.SetResult(result);
        }

        internal void Fail(Exception exception)
        {
            Ensure(Interlocked.Exchange(ref _completed, 1) == 0,
                "the test must publish only one terminal failure per source");
            _source.SetException(exception);
        }

        internal void Abort()
        {
            if (Interlocked.Exchange(ref _completed, 1) == 0)
                _source.SetResult(new FlushResult(isCanceled: true, isCompleted: false));
        }

        public override void Advance(int bytes) { }
        public override Memory<byte> GetMemory(int sizeHint = 0) => _buffer;
        public override Span<byte> GetSpan(int sizeHint = 0) => _buffer;
        public override void CancelPendingFlush() => Abort();
        public override void Complete(Exception? exception = null) { }

        public override ValueTask<FlushResult> FlushAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            FlushCancellation = cancellationToken;
            Interlocked.Increment(ref _flushCount);
            return new ValueTask<FlushResult>(this, _source.Version);
        }

        public FlushResult GetResult(short token)
        {
            Interlocked.Increment(ref _getResultCount);
            return _source.GetResult(token);
        }

        public ValueTaskSourceStatus GetStatus(short token) => _source.GetStatus(token);

        public void OnCompleted(
            Action<object?> continuation,
            object? state,
            short token,
            ValueTaskSourceOnCompletedFlags flags)
        {
            _source.OnCompleted(continuation, state, token, flags);
            _registered.TrySetResult();
        }
    }
}
