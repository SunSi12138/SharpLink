using System.IO.Pipelines;

namespace SharpLink.UnitTests.Runtime;

public sealed class SendPumpDeadlineDisposalTests
{
    internal static readonly TimeSpan BatchDelay = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(5);

    [Test]
    public async Task DisposalFailureAfterOneWayAdmissionMustReachThePumpAndDrainBothOwners()
    {
        var clock = new BatchClock();
        using var context = new SharpLinkRuntimeContextBuilder()
            .UseTimeProvider(clock)
            .Build(includeGeneratedAssemblyCatalog: false);
        var input = new Pipe();
        var output = new Pipe();
        var session = RpcSessionTestFixture.CreateSessionOverTestTransport(
            "batch-timer-disposal", input.Reader, output.Writer,
            RpcSessionTestFixture.ClientOptions(context, new RpcSessionFlushOptions(1024, BatchDelay)));
        Exception? disconnected = null;
        session.OnDisconnected += error => disconnected = error;
        try
        {
            var first = SendPumpPooledFlushTests.CreateFrame(progress: false, requestId: 1);
            session.SendPacket(first);
            await clock.Armed.Task.WaitAsync(TestTimeout);
            Ensure(first.ReturnCount == 0 && session.QueuedSendBytes == first.WrittenCount,
                "the first frame must still be staged when the batch timer is armed");

            var second = new SendPumpPooledFlushTests.CountingFrame();
            using (second.BeginPacketScope(ProtocolV2FrameType.Request, ProtocolV2FrameFlags.OneWay, 2))
                second.Write(new byte[ProtocolV2Constants.RequestPrefixBytes]);
            var prepared = session.PrepareOutboundFrame(second, default);
            // Queue admission precedes the signal. Only the physical receipt can fail now.
            Ensure(session.TryEnqueuePreparedFrame(prepared, true, default, null, out var emission, out var rejection)
                   && rejection is null, "the pump already owns the queued OneWay");
            try
            {
                await emission.AsTask().WaitAsync(TestTimeout);
                throw new Exception("the unflushed OneWay must fail");
            }
            catch (SharpLinkException failure) when (failure.Code == SharpLinkErrorCode.ConnectionClosed)
            {
                Ensure(ReferenceEquals(failure, disconnected) && ReferenceEquals(failure.InnerException, clock.Failure),
                    "the emission and disconnect must retain the same timer failure");
            }

            await session.DisposeAsync().AsTask().WaitAsync(TestTimeout);
            Ensure(first.ReturnCount == 1 && second.ReturnCount == 1 && session.QueuedSendBytes == 0,
                "the pump must return the staged and queued owners and release both reservations");
            var read = await output.Reader.ReadAsync().AsTask().WaitAsync(TestTimeout);
            Ensure(read.IsCompleted && read.Buffer.IsEmpty, "neither frame may reach the transport");
            output.Reader.AdvanceTo(read.Buffer.End);
        }
        finally
        {
            await output.Reader.CompleteAsync();
            await input.Writer.CompleteAsync();
            await session.DisposeAsync().AsTask().WaitAsync(TestTimeout);
        }
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task ShutdownMustJoinTimerDisposalFailureAfterDrainingTheStagedFrame(
        bool stopDuringCreation, bool timerThrowsCancellation)
    {
        var clock = timerThrowsCancellation
            ? new BatchClock { Failure = new OperationCanceledException("batch timer disposal") }
            : new BatchClock();
        using var context = new SharpLinkRuntimeContextBuilder()
            .UseTimeProvider(clock)
            .Build(includeGeneratedAssemblyCatalog: false);
        var input = new Pipe();
        var output = new Pipe();
        var session = RpcSessionTestFixture.CreateSessionOverTestTransport(
            "batch-timer-stop", input.Reader, output.Writer,
            RpcSessionTestFixture.ClientOptions(context, new RpcSessionFlushOptions(1024, BatchDelay)));
        var frame = SendPumpPooledFlushTests.CreateFrame(progress: false, requestId: 1);
        var disconnects = 0;
        session.OnDisconnected += _ => Interlocked.Increment(ref disconnects);
        var cancelledAtTimerDisposal = false;
        clock.OnDispose = () => cancelledAtTimerDisposal = session.LifetimeToken.IsCancellationRequested;
        Task? firstDispose = null;
        if (stopDuringCreation)
        {
            clock.OnCreate = () =>
            {
                clock.OnCreate = null;
                // Dispose cancels the session before CreateTimer returns. The timer's
                // own cancellation must still take precedence in the pump filter.
                if (timerThrowsCancellation)
                    firstDispose = session.DisposeAsync().AsTask();
                else
                    session.BeginShutdown();
                clock.Armed.TrySetResult();
            };
        }
        try
        {
            session.SendPacket(frame);
            await clock.Armed.Task.WaitAsync(TestTimeout);
            for (var attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    var stopping = firstDispose ?? session.DisposeAsync().AsTask();
                    firstDispose = null;
                    await stopping.WaitAsync(TestTimeout);
                    throw new Exception("shutdown lost the batch timer disposal failure");
                }
                catch (Exception error) when (ReferenceEquals(error, clock.Failure))
                {
                }
                Ensure(!timerThrowsCancellation || cancelledAtTimerDisposal,
                    "the session must already be cancelled when the timer throws cancellation");
                Ensure(frame.ReturnCount == 1 && session.QueuedSendBytes == 0 && clock.Inner.ActiveTimerCount == 0,
                    "the original failure must only escape after all physical owners drain");
                Ensure(disconnects == 1 && session.PublishedFailure is null,
                    "timer cleanup must preserve the stopping winner");
            }
        }
        finally
        {
            await output.Reader.CompleteAsync();
            await input.Writer.CompleteAsync();
        }
    }

    [Test]
    public async Task ShutdownDuringChangeUnwindMustNotReclassifyTheOriginalFailure()
    {
        var clock = new BatchClock();
        using var context = new SharpLinkRuntimeContextBuilder()
            .UseTimeProvider(clock)
            .Build(includeGeneratedAssemblyCatalog: false);
        var input = new Pipe();
        var output = new Pipe();
        var session = RpcSessionTestFixture.CreateSessionOverTestTransport(
            "batch-timer-unwind", input.Reader, output.Writer,
            RpcSessionTestFixture.ClientOptions(context, new RpcSessionFlushOptions(1024, BatchDelay)));
        var frame = SendPumpPooledFlushTests.CreateFrame(progress: false, requestId: 1);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposals = 0;
        clock.OnDispose = () => Interlocked.Increment(ref disposals);
        clock.OnChange = () =>
        {
            // Change fails first. During unwind, Stop disposes the same timer
            // and Dispose throws the very same exception object a second time.
            try { throw clock.Failure; }
            finally
            {
                session.BeginShutdown();
                stopped.TrySetResult();
            }
        };
        try
        {
            session.SendPacket(frame);
            await stopped.Task.WaitAsync(TestTimeout);
            await session.DisposeAsync().AsTask().WaitAsync(TestTimeout);
            Ensure(disposals == 1 && clock.Inner.ActiveTimerCount == 0,
                "shutdown must dispose the armed timer exactly once");
            Ensure(session.PublishedFailure is null && frame.ReturnCount == 1 && session.QueuedSendBytes == 0,
                "the change failure must not replace shutdown or retain the staged frame");
        }
        finally
        {
            await output.Reader.CompleteAsync();
            await input.Writer.CompleteAsync();
            await session.DisposeAsync().AsTask().WaitAsync(TestTimeout);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DeadlineWinnerPublishesBeforeReentrantTimerDisposal(bool pump)
    {
        var clock = new BatchClock();
        var signal = new WakeupSignal();
        var wait = pump ? signal.WaitForPumpAsync(clock, BatchDelay) : signal.WaitAsync(clock, BatchDelay);
        ValueTask<bool> next = default;
        clock.OnDispose = () =>
        {
            Ensure(wait.IsCompletedSuccessfully && !wait.Result,
                "timer disposal may depend on the batch released by this deadline");
            next = pump ? signal.WaitForPumpAsync() : signal.WaitAsync();
        };

        try
        {
            clock.Inner.Advance(BatchDelay);
            throw new Exception("the clock callback must preserve its disposal failure");
        }
        catch (InvalidOperationException error) when (ReferenceEquals(error, clock.Failure))
        {
        }
        Ensure(!next.IsCompleted && clock.Inner.ActiveTimerCount == 0,
            "retiring the expired arm must leave the reentrant wait intact");
        signal.Signal();
        Ensure(await next.ConfigureAwait(false), "the reentrant wait must receive its own signal");
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task OnlyTheClaimedWaitObservesTimerDisposalFailure(bool pump, bool signalDuringChange)
    {
        var clock = new BatchClock();
        var signal = new WakeupSignal();
        if (signalDuringChange)
            clock.OnChange = signal.Signal;
        var wait = pump ? signal.WaitForPumpAsync(clock, BatchDelay) : signal.WaitAsync(clock, BatchDelay);
        if (!signalDuringChange)
            signal.Signal();

        Ensure(wait.IsFaulted && clock.Inner.ActiveTimerCount == 0,
            "the winning path must publish the disposal error before returning");
        try
        {
            await wait.ConfigureAwait(false);
            throw new Exception("timer disposal failure was lost");
        }
        catch (InvalidOperationException error) when (ReferenceEquals(error, clock.Failure))
        {
        }

        var next = pump ? signal.WaitForPumpAsync() : signal.WaitAsync();
        Ensure(!next.IsCompleted, "a failed arm must not leave a signal behind");
        signal.Signal();
        Ensure(await next.ConfigureAwait(false), "the next generation must consume its own signal");
    }

    internal sealed class BatchClock : TimeProvider
    {
        internal bool ThrowOnDispose { get; init; } = true;
        internal readonly ManualTimeProvider Inner = new();
        internal readonly TaskCompletionSource Armed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Exception Failure { get; init; } = new InvalidOperationException("batch timer disposal");

        internal Action? OnCreate;
        internal Action? OnChange;
        internal Action? OnDispose;

        public override long TimestampFrequency => Inner.TimestampFrequency;
        public override long GetTimestamp() => Inner.GetTimestamp();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new BatchTimer(this, Inner.CreateTimer(callback, state, dueTime, period));
            OnCreate?.Invoke();
            return timer;
        }

        private sealed class BatchTimer(BatchClock clock, ITimer inner) : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                var changed = inner.Change(dueTime, period);
                if (changed && dueTime == BatchDelay)
                {
                    clock.Armed.TrySetResult();
                    clock.OnChange?.Invoke();
                }
                return changed;
            }

            public void Dispose()
            {
                inner.Dispose();
                clock.OnDispose?.Invoke();
                if (clock.ThrowOnDispose)
                    throw clock.Failure;
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return default;
            }
        }
    }

    private static void Ensure(bool condition, string message)
    {
        if (!condition)
            throw new Exception(message);
    }
}
