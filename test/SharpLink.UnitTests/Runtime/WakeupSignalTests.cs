using System.Threading;
using System.Threading.Tasks;

namespace SharpLink.UnitTests.Runtime;

public class WakeupSignalTests
{
    [Test]
    public async Task IdleObservationMustExcludeUnregisteredLatchedClaimedAndTimedArms()
    {
        var signal = new WakeupSignal();
        Task<bool>? consumer = null;
        try
        {
            Ensure(!signal.HasPendingIdleWait, "a new signal has no registered idle wait");
            signal.Signal();
            Ensure(!signal.HasPendingIdleWait, "a latched producer signal is not an idle wait");
            Ensure(await signal.WaitAsync(), "the initial latch must still be consumed");

            var pending = signal.WaitAsync();
            Ensure(!signal.HasPendingIdleWait, "publishing an arm alone must not report a waiting continuation");
            consumer = ConsumeAsync(pending);
            Ensure(signal.HasPendingIdleWait, "an untimed continuation must be observable before producer wake");
            signal.Signal();
            Ensure(!signal.HasPendingIdleWait, "a claimed arm is no longer a pending idle wait");
            Ensure(await consumer.WaitAsync(TimeSpan.FromSeconds(2)), "the observed arm must consume its real wake");

            var clock = new ManualTimeProvider();
            consumer = ConsumeAsync(signal.WaitAsync(clock, TimeSpan.FromSeconds(1)));
            Ensure(!signal.HasPendingIdleWait, "a timed batch wait must not be mistaken for an idle wait");
            clock.Advance(TimeSpan.FromSeconds(1));
            Ensure(!await consumer.WaitAsync(TimeSpan.FromSeconds(2)), "the timed arm must retain its deadline outcome");

            pending = signal.WaitAsync();
            Ensure(!signal.HasPendingIdleWait, "an old continuation must not mark the next unregistered generation idle");
            consumer = ConsumeAsync(pending);
            Ensure(signal.HasPendingIdleWait, "a fresh untimed generation must become observable again");
            signal.Signal();
            Ensure(await consumer.WaitAsync(TimeSpan.FromSeconds(2)), "a fresh generation still needs its own producer wake");
        }
        finally
        {
            signal.Signal();
            if (consumer is not null)
                await consumer.WaitAsync(TimeSpan.FromSeconds(2));
        }

        static async Task<bool> ConsumeAsync(ValueTask<bool> wait)
            => await wait.ConfigureAwait(false);
    }

    [Test]
    public async Task ClaimedArmMustNotLatchAStaleSignalForTheNextWait()
    {
        var signal = new WakeupSignal();

        var first = signal.WaitAsync();
        Ensure(!first.IsCompleted, "an armed wait without a signal must stay pending");
        signal.Signal();
        Ensure(first.IsCompletedSuccessfully, "a writer must complete the live arm");
        await first;

        // The successful claim above must not leave a latched signal behind:
        // the next arm has to wait for a real signal instead of completing
        // spuriously and forcing an empty pump iteration.
        var second = signal.WaitAsync();
        Ensure(!second.IsCompleted, "a claimed arm must not latch a stale signal");
        signal.Signal();
        Ensure(second.IsCompletedSuccessfully, "a fresh signal must complete the next arm");
        await second;
    }

    [Test]
    public async Task SignalArrivingBeforeTheArmIsLatchedAndConsumedSynchronously()
    {
        var signal = new WakeupSignal();

        signal.Signal();
        var wait = signal.WaitAsync();
        Ensure(wait.IsCompletedSuccessfully,
            "a signal that arrived before the arm was published must complete the arm synchronously");
        await wait;

        var next = signal.WaitAsync();
        Ensure(!next.IsCompleted, "the latched signal must not survive into the next arm");
    }

    [Test]
    public async Task TwoWritersCannotDoubleCompleteOneArm()
    {
        var signal = new WakeupSignal();
        var wait = signal.WaitAsync();

        // The arm token is the single arbiter: one writer claims the arm, the
        // other loses the race. The loser's signal is latched — its frame is already
        // queued, so it is a real wake for the next arm, not a stale residue.
        Parallel.For(0, 2, _ => signal.Signal());
        Ensure(wait.IsCompletedSuccessfully, "the arm must complete exactly once under concurrent writers");
        await wait;

        var next = signal.WaitAsync();
        Ensure(next.IsCompletedSuccessfully, "the losing writer's latch is a real queued wake for the next arm");
        await next;
    }

    [Test]
    public async Task LateLatchCrossingArmPublicationStillCompletesTheArm()
    {
        // The exact lost-wakeup interleaving from the review: the writer observes the idle
        // state and pauses; WaitAsync publishes the arm and consumes the (still empty)
        // latch; the writer then latches. The latch write lands after the arm publication
        // was already latched-checked, so the pending arm must still be completed by the
        // writer's re-check loop — otherwise the queued frame sleeps forever.
        var signal = new WakeupSignal();
        var observedIdle = new ManualResetEventSlim(initialState: false);
        var releaseWriter = new ManualResetEventSlim(initialState: false);
        signal.BeforeLatchWrite = () =>
        {
            observedIdle.Set();
            releaseWriter.Wait();
        };

        var writer = LongRunningTestWorker.Run(signal.Signal);
        Ensure(observedIdle.Wait(TimeSpan.FromSeconds(5)), "the writer must reach the latch path");

        var wait = signal.WaitAsync();
        Ensure(!wait.IsCompleted, "the arm must stay pending while the writer is parked");

        releaseWriter.Set();
        Ensure(writer.Wait(TimeSpan.FromSeconds(5)), "the writer must finish");

        Ensure(wait.IsCompletedSuccessfully,
            "a latch landing after arm publication must still complete the pending arm");
        await wait;

        // The late-latch claim returned the state to idle: no residue for the next arm.
        var next = signal.WaitAsync();
        Ensure(!next.IsCompleted, "the late-latch claim must not leave a stale latch");
    }

    [Test]
    public async Task TimedWaitDeadlineClaimsTheSameArmAndReturnsFalse()
    {
        var clock = new ManualTimeProvider();
        var signal = new WakeupSignal();

        var wait = signal.WaitAsync(clock, TimeSpan.FromMilliseconds(10));
        Ensure(!wait.IsCompleted, "timed wait must remain pending before its deadline");
        Ensure(clock.ActiveTimerCount == 1, "timed wait must own exactly one timer");

        clock.Advance(TimeSpan.FromMilliseconds(10));

        Ensure(wait.IsCompletedSuccessfully, "deadline must complete the armed wait");
        Ensure(!await wait, "deadline winner must be surfaced as false");
        Ensure(clock.ActiveTimerCount == 0, "deadline completion must dispose its timer");

        var next = signal.WaitAsync();
        Ensure(!next.IsCompleted, "deadline completion must not leave a stale wake for the next arm");
    }

    [Test]
    public async Task ProducerSignalCancelsTimedArmAndAStaleTimerCannotCompleteTheNextArm()
    {
        var clock = new ManualTimeProvider();
        var signal = new WakeupSignal();

        var first = signal.WaitAsync(clock, TimeSpan.FromSeconds(1));
        Ensure(clock.ActiveTimerCount == 1, "timed arm must publish one timer");

        signal.Signal();
        Ensure(first.IsCompletedSuccessfully, "producer signal must claim the timed arm");
        Ensure(await first, "producer winner must be surfaced as true");
        Ensure(clock.ActiveTimerCount == 0, "producer claim must dispose the arm's timer");

        var second = signal.WaitAsync();
        Ensure(!second.IsCompleted, "the next arm must start clean");
        clock.Advance(TimeSpan.FromSeconds(2));
        Ensure(!second.IsCompleted, "a disposed timer from the prior generation must not complete a later arm");

        signal.Signal();
        Ensure(await second, "a real producer signal must still complete the later arm");
    }

    [Test]
    public async Task LatchedProducerSignalWinsTimedArmWithoutPublishingATimer()
    {
        var clock = new ManualTimeProvider();
        var signal = new WakeupSignal();

        signal.Signal();
        var wait = signal.WaitAsync(clock, TimeSpan.FromSeconds(1));

        Ensure(wait.IsCompletedSuccessfully, "a latched producer signal must complete timed arm synchronously");
        Ensure(await wait, "latched producer signal must win over the not-yet-armed deadline");
        Ensure(clock.ActiveTimerCount == 0, "synchronous producer win must not leave a timer behind");
    }

    [Test]
    public async Task ConsumedObservedLatchMustNotShortenASubsequentTimedWait()
    {
        var clock = new ManualTimeProvider();
        var signal = new WakeupSignal();

        // Model the pump having already drained the frame associated with this coalesced signal.
        signal.Signal();
        signal.ConsumeLatched();

        var wait = signal.WaitAsync(clock, TimeSpan.FromMilliseconds(10));
        Ensure(!wait.IsCompleted, "an already-observed latch must not complete the timed wait");
        clock.Advance(TimeSpan.FromMilliseconds(10));
        Ensure(!await wait, "after consuming the old latch, the deadline must be the winner");
    }

    [Test]
    public async Task PumpContinuationIsQueuedRatherThanInvokedOnTheProducerThread()
    {
        var signal = new WakeupSignal();
        var wait = signal.WaitAsync();
        var resumedThread = 0;
        async Task ConsumeAsync()
        {
            Ensure(await wait.ConfigureAwait(false), "producer must signal true");
            resumedThread = Environment.CurrentManagedThreadId;
        }
        var consumer = ConsumeAsync();
        var producerThread = 0;
        var producer = new Thread(() =>
        {
            producerThread = Environment.CurrentManagedThreadId;
            signal.Signal();
        });
        producer.Start();
        Ensure(producer.Join(TimeSpan.FromSeconds(5)), "producer must finish");
        await consumer.WaitAsync(TimeSpan.FromSeconds(5));
        Ensure(resumedThread != producerThread, "pump must not execute inline on producer");
    }

    [Test]
    public async Task GloballyQueuedWakeCanRearmAcrossConcurrentMailboxBursts()
    {
        const int producerCount = 4;
        const int perProducer = 10_000;
        var mailbox = new System.Collections.Concurrent.ConcurrentQueue<int>();
        var signal = new WakeupSignal();
        async Task ConsumeAsync()
        {
            var seen = new bool[producerCount * perProducer];
            var received = 0;
            while (received < seen.Length)
            {
                while (mailbox.TryDequeue(out var value))
                {
                    Ensure(!seen[value], "mailbox item must be consumed exactly once");
                    seen[value] = true;
                    received++;
                }
                if (received < seen.Length)
                    await signal.WaitAsync().ConfigureAwait(false);
            }
        }
        var consumer = ConsumeAsync();
        var producers = new Task[producerCount];
        for (var index = 0; index < producers.Length; index++)
        {
            var producerId = index;
            producers[index] = Task.Run(() =>
            {
                for (var item = 0; item < perProducer; item++)
                {
                    mailbox.Enqueue(producerId * perProducer + item);
                    signal.Signal();
                }
            });
        }
        await Task.WhenAll(producers).WaitAsync(TimeSpan.FromSeconds(10));
        await consumer.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Test]
    public async Task ContextAwareContinuationRetainsItsCapturedExecutionContext()
    {
        var ambient = new AsyncLocal<string?>();
        var signal = new WakeupSignal();
        var wait = signal.WaitAsync();
        var completion = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        ambient.Value = "registered";
        var awaiter = wait.GetAwaiter();
        awaiter.OnCompleted(() =>
        {
            try
            {
                _ = awaiter.GetResult();
                completion.SetResult(ambient.Value);
            }
            catch (Exception error)
            {
                completion.SetException(error);
            }
        });
        ambient.Value = "producer";
        signal.Signal();
        Ensure(await completion.Task.WaitAsync(TimeSpan.FromSeconds(5)) == "registered",
            "context-aware consumers must keep execution-context flow");
        ambient.Value = null;
    }

    [Test]
    public void ConfiguredIdlePumpRegistrationAllocatesNothingInAllThreeSchedules()
    {
        // Register on this dedicated synchronous caller; the callback runs as the
        // actual queued work item on another thread. Warm each path before counting.
        var signal = new WakeupSignal();
        using var resumed = new SemaphoreSlim(0, 1);
        var callerThread = Environment.CurrentManagedThreadId;
        var resumedThread = 0;
        var calls = 0;
        Action callback = () =>
        {
            resumedThread = Environment.CurrentManagedThreadId;
            Interlocked.Increment(ref calls);
            resumed.Release();
        };

        for (var schedule = 0; schedule < 3; schedule++)
        {
            for (var iteration = 0; iteration < 80; iteration++)
            {
                var wait = signal.WaitForPumpAsync();
                var awaiter = wait.ConfigureAwait(false).GetAwaiter();
                Ensure(!signal.HasPendingIdleWait, "unregistered idle arm must not count as parked");
                if (schedule == 1)
                    signal.Signal();
                Ensure(awaiter.IsCompleted == (schedule == 1), "unexpected pre-registration status");
                if (schedule == 2)
                    signal.Signal(); // Complete between observed Pending and registration.

                var before = GC.GetAllocatedBytesForCurrentThread();
                awaiter.UnsafeOnCompleted(callback);
                var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
                if (schedule == 0)
                {
                    Ensure(signal.HasPendingIdleWait, "registered idle arm must be observable");
                    signal.Signal();
                }
                Ensure(resumed.Wait(TimeSpan.FromSeconds(5)), "queued continuation must run");
                Ensure(awaiter.GetResult(), "idle wake must return true");
                Ensure(resumedThread != callerThread, "registration or completion must not invoke inline");
                Ensure(!signal.HasPendingIdleWait, "completed idle arm must no longer be parked");
                Ensure(calls == schedule * 80 + iteration + 1, "exactly one callback per arm");
                if (iteration >= 16)
                    Ensure(bytes == 0, "warmed configured idle registration must allocate zero bytes");
            }
        }
    }

    [Test]
    public async Task QueuedImmediatePumpDeadlineCannotFinishARealTimerArm()
    {
        var work = new Queue<IThreadPoolWorkItem>();
        var signal = new WakeupSignal(work.Enqueue);
        var first = signal.WaitForPumpAsync(TimeProvider.System, TimeSpan.FromTicks(1));
        Ensure(!first.IsCompleted && work.Count == 1, "the zero-due deadline is a queued contender");
        signal.Signal();
        Ensure(await first.ConfigureAwait(false), "a producer can still win before that work runs");

        var clock = new ManualTimeProvider();
        var delay = TimeSpan.FromTicks(1);
        var next = signal.WaitForPumpAsync(clock, delay);
        Ensure(clock.ActiveTimerCount == 1, "a custom provider keeps its own sub-millisecond timer");
        work.Dequeue().Execute();
        Ensure(!next.IsCompleted, "an old queued item cannot expire the next real-timer arm");
        clock.Advance(delay);
        Ensure(!await next.ConfigureAwait(false), "only its own timer may expire the next arm");
    }

    [Test]
    public async Task ImmediatePumpDeadlineCoalescesOnlyAnExplicitlyQueuedNewArm()
    {
        var work = new Queue<IThreadPoolWorkItem>();
        var signal = new WakeupSignal(work.Enqueue);
        var first = signal.WaitForPumpAsync(TimeProvider.System, TimeSpan.Zero);
        signal.Signal();
        Ensure(await first.ConfigureAwait(false), "the producer claim must win the first generation");

        var next = signal.WaitForPumpAsync(TimeProvider.System, TimeSpan.Zero);
        Ensure(!next.IsCompleted && work.Count == 1, "explicit zero-due arms share at most one queued item");
        work.Dequeue().Execute();
        Ensure(!await next.ConfigureAwait(false), "the work must expire the new explicitly queued arm");

        var idle = signal.WaitForPumpAsync();
        Ensure(!idle.IsCompleted && work.Count == 0, "a consumed deadline must not leak into idle");
        signal.Signal();
        Ensure(await idle.ConfigureAwait(false), "the idle arm still requires a real signal");
    }

    [Test]
    public async Task LatchedSignalDoesNotScheduleAnImmediatePumpDeadline()
    {
        var work = new Queue<IThreadPoolWorkItem>();
        var signal = new WakeupSignal(work.Enqueue);
        signal.Signal();
        var wait = signal.WaitForPumpAsync(TimeProvider.System, TimeSpan.Zero);
        Ensure(wait.IsCompletedSuccessfully && await wait.ConfigureAwait(false), "the latched producer wins");
        Ensure(work.Count == 0, "an already won arm requires no deadline work");
    }

    private static void VerifyTimedPumpRegistration(bool deadlineWins, bool late)
    {
        var signal = new WakeupSignal();
        var clock = new ManualTimeProvider();
        var delay = TimeSpan.FromMilliseconds(10);
        var wait = signal.WaitForPumpAsync(clock, delay);
        var awaiter = wait.ConfigureAwait(false).GetAwaiter();
        Ensure(!awaiter.IsCompleted && !signal.HasPendingIdleWait, "a timed arm starts pending, not idle");
        Ensure(clock.ActiveTimerCount == 1, "the generation owns its timer");
        var callerThread = Environment.CurrentManagedThreadId;
        using var queued = new SemaphoreSlim(0, 1);
        var resumedThread = 0;
        var calls = 0;

        void Win()
        {
            if (deadlineWins)
                clock.Advance(delay);
            else
                signal.Signal();
        }

        if (late)
            Win();
        awaiter.UnsafeOnCompleted(() =>
        {
            resumedThread = Environment.CurrentManagedThreadId;
            Interlocked.Increment(ref calls);
            queued.Release();
        });
        if (!late)
            Win();

        Ensure(queued.Wait(TimeSpan.FromSeconds(5)), "configured timed continuation must run");
        Ensure(awaiter.GetResult() != deadlineWins, "the continuation must observe the winning outcome");
        Ensure(resumedThread != callerThread && Volatile.Read(ref calls) == 1, "the pump must be queued exactly once");
        Ensure(clock.ActiveTimerCount == 0, "the winning generation must dispose its own timer");

        var next = signal.WaitForPumpAsync(clock, delay);
        Ensure(!next.IsCompleted, "the next generation must start pending");
        signal.Signal();
        Ensure(next.IsCompletedSuccessfully && next.Result, "deadline result must not leak into the next arm");
        Ensure(clock.ActiveTimerCount == 0, "the next generation must retire its timer");
    }

    [Test]
    public async Task ConfiguredIdlePumpAlternatesWithCoreTimedAndLatchedArms()
    {
        // Both winner values and both registration orders must survive source reuse.
        VerifyTimedPumpRegistration(deadlineWins: false, late: false);
        VerifyTimedPumpRegistration(deadlineWins: false, late: true);
        VerifyTimedPumpRegistration(deadlineWins: true, late: false);
        VerifyTimedPumpRegistration(deadlineWins: true, late: true);

        var signal = new WakeupSignal();
        var clock = new ManualTimeProvider();
        for (var iteration = 0; iteration < 64; iteration++)
        {
            var idle = signal.WaitForPumpAsync();
            Ensure(!idle.IsCompleted, "fresh idle arm must be pending");
            signal.Signal();
            Ensure(idle.IsCompletedSuccessfully && await idle.ConfigureAwait(false),
                "synchronous consumption must allow immediate rearm");

            var deadline = signal.WaitAsync(clock, TimeSpan.FromMilliseconds(1));
            var consumer = ConsumeAsync(deadline);
            clock.Advance(TimeSpan.FromMilliseconds(1));
            Ensure(!await consumer.WaitAsync(TimeSpan.FromSeconds(5)), "timed Core outcome must remain false");
            Ensure(clock.ActiveTimerCount == 0, "old timer must be disposed");

            signal.Signal();
            var latched = signal.WaitForPumpAsync();
            Ensure(latched.IsCompletedSuccessfully && await latched.ConfigureAwait(false),
                "latched signal must be consumed synchronously by the idle source");

            var ordinary = signal.WaitAsync();
            Ensure(!ordinary.IsCompleted, "idle source must not leave a stale latch for Core");
            signal.Signal();
            Ensure(await ordinary.ConfigureAwait(false), "ordinary Core wait must remain usable");
        }

        static async Task<bool> ConsumeAsync(ValueTask<bool> wait)
            => await wait.ConfigureAwait(false);
    }

    [Test]
    public async Task ConfiguredIdlePumpRearmsUnderConcurrentProducers()
    {
        const int producerCount = 4;
        const int perProducer = 10_000;
        var mailbox = new System.Collections.Concurrent.ConcurrentQueue<int>();
        var signal = new WakeupSignal();

        async Task ConsumeAsync()
        {
            var seen = new bool[producerCount * perProducer];
            var received = 0;
            while (received < seen.Length)
            {
                while (mailbox.TryDequeue(out var value))
                {
                    Ensure(!seen[value], "mailbox item must be consumed exactly once");
                    seen[value] = true;
                    received++;
                }
                if (received < seen.Length)
                    await signal.WaitForPumpAsync().ConfigureAwait(false);
            }
        }

        var consumer = ConsumeAsync();
        var producers = new Task[producerCount];
        for (var index = 0; index < producers.Length; index++)
        {
            var producerId = index;
            producers[index] = Task.Run(() =>
            {
                for (var item = 0; item < perProducer; item++)
                {
                    mailbox.Enqueue(producerId * perProducer + item);
                    signal.Signal();
                }
            });
        }
        await Task.WhenAll(producers).WaitAsync(TimeSpan.FromSeconds(10));
        await consumer.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Test]
    public async Task ConfiguredIdlePumpLateLatchCrossingStillWakesAndDoesNotLeak()
    {
        var signal = new WakeupSignal();
        using var observedIdle = new ManualResetEventSlim(false);
        using var releaseWriter = new ManualResetEventSlim(false);
        signal.BeforeLatchWrite = () =>
        {
            observedIdle.Set();
            releaseWriter.Wait();
        };
        var writer = LongRunningTestWorker.Run(signal.Signal);
        ValueTask<bool> wait;
        try
        {
            Ensure(observedIdle.Wait(TimeSpan.FromSeconds(5)), "writer must reach latch crossing");
            wait = signal.WaitForPumpAsync();
            Ensure(!wait.IsCompleted, "published idle wait must still be pending");
        }
        finally
        {
            releaseWriter.Set();
        }
        Ensure(writer.Wait(TimeSpan.FromSeconds(5)), "writer must finish");
        Ensure(wait.IsCompletedSuccessfully && await wait.ConfigureAwait(false),
            "latch crossing must complete the correct idle generation");
        signal.BeforeLatchWrite = null;
        var next = signal.WaitForPumpAsync();
        Ensure(!next.IsCompleted, "crossing must not leave a stale latch");
        signal.Signal();
        Ensure(await next.ConfigureAwait(false), "new generation must consume its own signal");
    }

    private static void Ensure(bool condition, string message)
    {
        if (!condition)
            throw new Exception(message);
    }
}
