using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using SharpLink.Client;
using SharpLink.Sdk;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.UnitTests.Client;

public partial class SharpLinkClientInterceptorDeadlineTests
{
    private static async Task VerifyRacePoolAsync()
    {
        var clock = new ManualTimeProvider();
        var pool = new UnaryInterceptorDeadlineRace.RetainedPool(clock);
        var firstSource = new PendingShortCircuitInterceptor(sourceBacked: true);
        var first = pool.Rent(firstSource.CreateInvocation(), RpcDeadline.Create(TimeSpan.FromSeconds(5), clock));
        var firstReady = first.WaitForReadyAsync();
        Ensure(!firstReady.IsCompleted, "the original source must suspend");
        firstSource.Publish(0, new InvalidOperationException(), default, value: 71);
        await firstReady.AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Ensure(first.TryClaim(out var firstResult) && firstResult.GetValue<int>() == 71,
            "the first physical result must be consumed before successful claim");
        first.Dispose();
        Ensure(firstSource.Consumptions == 1 && clock.ActiveTimerCount == 0,
            "successful return drains the original source and timer");

        var lateSource = new PendingShortCircuitInterceptor(sourceBacked: true);
        var late = pool.Rent(lateSource.CreateInvocation(), RpcDeadline.Create(TimeSpan.FromSeconds(10), clock));
        Ensure(ReferenceEquals(first, late), "a successfully drained owner should be reused");
        var lateReady = late.WaitForReadyAsync();
        clock.Advance(TimeSpan.FromSeconds(5));
        Ensure(!lateReady.IsCompleted, "the previous deadline must not complete a new lease");
        clock.Advance(TimeSpan.FromSeconds(5));
        await lateReady.AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Ensure(!late.TryClaim(out _) && lateSource.Consumptions == 0,
            "deadline completes logically without consuming the pending source");
        late.Dispose();

        var nextSource = new PendingShortCircuitInterceptor(sourceBacked: true);
        var next = pool.Rent(nextSource.CreateInvocation(), RpcDeadline.Create(TimeSpan.FromSeconds(5), clock));
        Ensure(!ReferenceEquals(late, next), "an expired owner with pending source must not be retained");
        var nextReady = next.WaitForReadyAsync();
        lateSource.Publish(1, new InvalidOperationException("late fault"), default);
        await lateSource.Consumed.WaitAsync(TimeSpan.FromSeconds(5));
        Ensure(lateSource.Consumptions == 1 && !nextReady.IsCompleted,
            "late source fault is consumed once and cannot complete the next owner");
        nextSource.Publish(0, new InvalidOperationException(), default, value: 79);
        await nextReady.AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Ensure(next.TryClaim(out var nextResult) && nextResult.GetValue<int>() == 79,
            "a subsequent lease receives only its own source result");
        next.Dispose();

        // Error and cancellation claims are not eligible for retention.
        foreach (var outcome in new[] { 1, 2 })
        {
            var failingPool = new UnaryInterceptorDeadlineRace.RetainedPool(clock);
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();
            var expected = new InvalidOperationException("source failure");
            var failingSource = new PendingShortCircuitInterceptor(sourceBacked: true);
            var failed = failingPool.Rent(failingSource.CreateInvocation(),
                RpcDeadline.Create(TimeSpan.FromSeconds(5), clock));
            var ready = failed.WaitForReadyAsync();
            failingSource.Publish(outcome, expected, cancellation.Token);
            await ready.AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Exception? error = null;
            try { _ = failed.TryClaim(out _); }
            catch (Exception exception) { error = exception; }
            Ensure(outcome == 1 ? ReferenceEquals(error, expected) :
                error is OperationCanceledException canceled && canceled.CancellationToken == cancellation.Token,
                "a source failure or cancellation preserves original identity");
            failed.Dispose();
            var following = failingPool.Rent(new ValueTask<SharpLinkClientInvocationResult>(
                new SharpLinkClientInvocationResult(81)), RpcDeadline.Create(TimeSpan.FromSeconds(5), clock));
            Ensure(!ReferenceEquals(failed, following), "error and cancellation owners are one-shot");
            await following.WaitForReadyAsync();
            Ensure(following.TryClaim(out var value) && value.GetValue<int>() == 81,
                "a following call does not inherit the previous error");
            following.Dispose();
        }
        Ensure(clock.ActiveTimerCount == 0, "all previous timer owners are disposed");
    }

    private static async Task VerifyDeferredTimerDisposalAsync()
    {
        // Simulate the System timer's DisposeAsync returning an incomplete
        // quiescence receipt because a callback is already queued. The first
        // owner must remain permanently excluded from the pool.
        var clock = new DeferredDisposalProvider();
        var pool = new UnaryInterceptorDeadlineRace.RetainedPool(clock);
        var source = new PendingShortCircuitInterceptor(sourceBacked: true);
        var first = pool.Rent(source.CreateInvocation(), RpcDeadline.Create(TimeSpan.FromSeconds(5), clock));
        var ready = first.WaitForReadyAsync();
        var oldTimer = clock.FirstTimer ?? throw new InvalidOperationException("expected armed timer");
        source.Publish(0, new InvalidOperationException(), default);
        await ready.AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Ensure(first.TryClaim(out _), "source wins while the timer has an outstanding callback receipt");

        var release = LongRunningTestWorker.Run(first.Dispose);
        try
        {
            await release.WaitAsync(TimeSpan.FromSeconds(5));
            Ensure(oldTimer.AsyncDisposeCalls == 1 && !oldTimer.DisposalCompleted,
                "Dispose must not wait for an outstanding timer callback");

            var nextSource = new PendingShortCircuitInterceptor(sourceBacked: true);
            var next = pool.Rent(nextSource.CreateInvocation(), RpcDeadline.Create(TimeSpan.FromSeconds(10), clock));
            Ensure(!ReferenceEquals(first, next), "an incompletely disposed timer owner cannot be reused");
            var nextReady = next.WaitForReadyAsync();

            oldTimer.FireQueuedCallback();
            oldTimer.CompleteDisposal();
            Ensure(!nextReady.IsCompleted, "the queued old timer must not publish a new lease");
            nextSource.Publish(0, new InvalidOperationException(), default, value: 83);
            await nextReady.AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Ensure(next.TryClaim(out var value) && value.GetValue<int>() == 83,
                "next lease receives its own result after delayed timer cleanup");
            next.Dispose();

            var following = pool.Rent(new ValueTask<SharpLinkClientInvocationResult>(
                new SharpLinkClientInvocationResult(89)), RpcDeadline.Create(TimeSpan.FromSeconds(5), clock));
            Ensure(ReferenceEquals(next, following),
                "only synchronously quiesced successful owners are retained");
            await following.WaitForReadyAsync();
            Ensure(following.TryClaim(out _), "retained owner can be used again");
            following.Dispose();
        }
        finally
        {
            oldTimer.CompleteDisposal();
            await LongRunningTestWorker.JoinAsync(release, TimeSpan.FromSeconds(5));
        }
        Ensure(clock.ActiveTimerCount == 0, "deferred and ordinary timers are both disposed");
    }

    private static void VerifyRacePoolCapacity()
    {
        var clock = new ManualTimeProvider();
        var pool = new UnaryInterceptorDeadlineRace.RetainedPool(clock);
        var count = UnaryInterceptorDeadlineRace.RetainedPool.Capacity + 1;
        var first = new UnaryInterceptorDeadlineRace[count];
        var second = new UnaryInterceptorDeadlineRace[count];
        for (var i = 0; i < count; i++)
            first[i] = RentCompleted();
        var initial = new HashSet<UnaryInterceptorDeadlineRace>(first);
        Ensure(initial.Count == count, "concurrent rentals must be distinct");
        foreach (var owner in first)
            owner.Dispose();

        var reused = 0;
        for (var i = 0; i < count; i++)
        {
            second[i] = RentCompleted();
            if (initial.Contains(second[i]))
                reused++;
        }
        Ensure(reused == UnaryInterceptorDeadlineRace.RetainedPool.Capacity &&
            new HashSet<UnaryInterceptorDeadlineRace>(second).Count == count,
            "retention is capped and overflow remains independently usable");
        foreach (var owner in second)
            owner.Dispose();

        UnaryInterceptorDeadlineRace RentCompleted()
        {
            var owner = pool.Rent(new ValueTask<SharpLinkClientInvocationResult>(
                new SharpLinkClientInvocationResult(97)), RpcDeadline.Create(TimeSpan.FromSeconds(5), clock));
            owner.WaitForReadyAsync().GetAwaiter().GetResult();
            Ensure(owner.TryClaim(out _), "completed source claim");
            return owner;
        }
    }

    private static async Task VerifySharedDeadlineSchedulerAsync()
    {
        var clock = new SchedulerTestProvider();
        using var scheduler = new UnaryInterceptorDeadlineScheduler(clock, shardCount: 1);
        var pool = new UnaryInterceptorDeadlineRace.RetainedPool(clock, scheduler);
        var ambient = new AsyncLocal<object?> { Value = new object() };
        var expectedAmbient = ambient.Value;

        var firstSource = new PendingShortCircuitInterceptor(sourceBacked: true);
        var secondSource = new PendingShortCircuitInterceptor(sourceBacked: true);
        var first = pool.Rent(firstSource.CreateInvocation(), RpcDeadline.Create(TimeSpan.FromSeconds(5), clock));
        var second = pool.Rent(secondSource.CreateInvocation(), RpcDeadline.Create(TimeSpan.FromSeconds(2), clock));
        var firstReady = first.WaitForReadyAsync().AsTask();
        var secondReady = second.WaitForReadyAsync().AsTask();
        Ensure(!firstReady.IsCompleted && !secondReady.IsCompleted && clock.CreatedTimerCount == 1,
            "two concurrent waits share one lazily created timer");
        Ensure(clock.TimerCreatedWithFlowSuppressed && !ExecutionContext.IsFlowSuppressed() &&
            ReferenceEquals(ambient.Value, expectedAmbient),
            "shared timer creation must not capture the first call's ambient context");

        clock.Advance(TimeSpan.FromSeconds(2));
        await secondReady.WaitAsync(TimeSpan.FromSeconds(5));
        Ensure(!second.TryClaim(out _) && !firstReady.IsCompleted,
            "an earlier inserted deadline must rearm the shared timer without expiring the later source");
        second.Dispose();
        Ensure(secondSource.Consumptions == 0,
            "a shared timer does not consume the abandoned physical source");
        secondSource.Publish(1, new InvalidOperationException("late shared deadline fault"), default);
        await secondSource.Consumed.WaitAsync(TimeSpan.FromSeconds(5));

        clock.Advance(TimeSpan.FromSeconds(3));
        await firstReady.WaitAsync(TimeSpan.FromSeconds(5));
        Ensure(!first.TryClaim(out _), "the later registered deadline is still delivered");
        first.Dispose();
        firstSource.Publish(0, new InvalidOperationException(), default);
        await firstSource.Consumed.WaitAsync(TimeSpan.FromSeconds(5));

        // No timer callback is run when the original source becomes terminal
        // exactly at its deadline. The logical claim still uses absolute time.
        var boundarySource = new PendingShortCircuitInterceptor(sourceBacked: true);
        var boundary = pool.Rent(boundarySource.CreateInvocation(), RpcDeadline.Create(TimeSpan.FromSeconds(2), clock));
        var boundaryReady = boundary.WaitForReadyAsync().AsTask();
        clock.AdvanceWithoutRunningTimers(TimeSpan.FromSeconds(2));
        boundarySource.Publish(1, new InvalidOperationException("boundary fault"), default);
        await boundaryReady.WaitAsync(TimeSpan.FromSeconds(5));
        Ensure(!boundary.TryClaim(out _), "source fault cannot replace an expired absolute deadline");
        boundary.Dispose();

        var followingSource = new PendingShortCircuitInterceptor(sourceBacked: true);
        var following = pool.Rent(followingSource.CreateInvocation(), RpcDeadline.Create(TimeSpan.FromSeconds(5), clock));
        var followingReady = following.WaitForReadyAsync().AsTask();
        followingSource.Publish(0, new InvalidOperationException(), default, value: 101);
        await followingReady.WaitAsync(TimeSpan.FromSeconds(5));
        Ensure(following.TryClaim(out var result) && result.GetValue<int>() == 101,
            "a source that succeeds before its deadline remains authoritative");
        following.Dispose();
        Ensure(firstSource.Consumptions == 1 && secondSource.Consumptions == 1 &&
            boundarySource.Consumptions == 1 && followingSource.Consumptions == 1,
            "each shared-scheduler source has exactly one physical consumer");
        Ensure(clock.CreatedTimerCount == 1 && clock.ActiveTimerCount == 1,
            "all drained waits retain just the single shard timer");
        scheduler.Dispose();
        Ensure(clock.ActiveTimerCount == 0, "a drained test scheduler releases its timer");
    }

    private static async Task VerifyStaleSharedDeadlineNotificationAsync()
    {
        var clock = new ManualTimeProvider();
        using var scheduler = new UnaryInterceptorDeadlineScheduler(clock, shardCount: 1);
        var pool = new UnaryInterceptorDeadlineRace.RetainedPool(clock, scheduler);
        var firstSource = new PendingShortCircuitInterceptor(sourceBacked: true);
        var first = pool.Rent(firstSource.CreateInvocation(), RpcDeadline.Create(TimeSpan.FromSeconds(5), clock));
        var firstReady = first.WaitForReadyAsync().AsTask();
        firstSource.Publish(0, new InvalidOperationException(), default, value: 103);
        await firstReady.WaitAsync(TimeSpan.FromSeconds(5));
        Ensure(first.TryClaim(out var firstResult) && firstResult.GetValue<int>() == 103,
            "claim the old lease successfully before its deadline");

        var popped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseNotification = new ManualResetEventSlim();
        scheduler.BeforeNotifyForTests = () =>
        {
            popped.TrySetResult();
            if (!releaseNotification.Wait(TimeSpan.FromSeconds(10)))
                throw new TimeoutException("shared deadline notification was not released");
        };
        var scan = LongRunningTestWorker.Run(() => clock.Advance(TimeSpan.FromSeconds(5)));
        try
        {
            await popped.Task.WaitAsync(TimeSpan.FromSeconds(5));
            first.Dispose();
            var nextSource = new PendingShortCircuitInterceptor(sourceBacked: true);
            var next = pool.Rent(nextSource.CreateInvocation(), RpcDeadline.Create(TimeSpan.FromSeconds(10), clock));
            Ensure(ReferenceEquals(first, next), "force the old owner to be rented before notification delivery");
            var nextReady = next.WaitForReadyAsync().AsTask();
            Ensure(!nextReady.IsCompleted, "the new lease must really be pending");

            releaseNotification.Set();
            await scan.WaitAsync(TimeSpan.FromSeconds(5));
            scheduler.BeforeNotifyForTests = null;
            Ensure(!nextReady.IsCompleted,
                "the popped old deadline notification must fail the new lease version check");
            clock.Advance(TimeSpan.FromSeconds(5));
            Ensure(!nextReady.IsCompleted, "the new absolute deadline is still in the future");
            nextSource.Publish(0, new InvalidOperationException(), default, value: 107);
            await nextReady.WaitAsync(TimeSpan.FromSeconds(5));
            Ensure(next.TryClaim(out var result) && result.GetValue<int>() == 107 &&
                nextSource.Consumptions == 1 && firstSource.Consumptions == 1,
                "the reused owner accepts only its new physical result");
            next.Dispose();
        }
        finally
        {
            releaseNotification.Set();
            await LongRunningTestWorker.JoinAsync(scan, TimeSpan.FromSeconds(5));
            scheduler.BeforeNotifyForTests = null;
        }
    }

    private static async Task VerifySharedSchedulerOverflowAsync()
    {
        await VerifySharedSchedulerOverflowAsync(1);
        await VerifySharedSchedulerOverflowAsync(2);
        await VerifyMixedDeadlineOwnersAsync();
        await VerifyCancellableOwnersAsync();
    }

    private static async Task VerifySharedSchedulerOverflowAsync(int shardCount)
    {
        var clock = new ManualTimeProvider();
        using var scheduler = new UnaryInterceptorDeadlineScheduler(clock, shardCount: shardCount);
        var pool = new UnaryInterceptorDeadlineRace.RetainedPool(clock, scheduler);
        // Every registration below starts on the same thread. Two shards
        // must fill both the home and its donor before any private fallback.
        var count = shardCount * UnaryInterceptorDeadlineScheduler.ShardCapacity + 1;
        var owners = new UnaryInterceptorDeadlineRace.Receipt<SharpLinkClientInvocationResult>[count];
        var sources = new PendingShortCircuitInterceptor[count];
        var ready = new Task[count];
        for (var i = 0; i < count; i++)
        {
            var source = sources[i] = new PendingShortCircuitInterceptor(sourceBacked: true);
            owners[i] = pool.Rent(source.CreateInvocation(),
                RpcDeadline.Create(TimeSpan.FromSeconds(i == count - 1 ? 1 : 10), clock));
            ready[i] = owners[i].WaitForReadyAsync().AsTask();
            Ensure(!ready[i].IsCompleted, "every overflow fixture source must initially be pending");
        }

        Ensure(clock.CreatedTimerCount == shardCount + 1,
            "all available donor capacity must be used before one independent fallback timer");
        clock.Advance(TimeSpan.FromSeconds(1));
        await ready[^1].WaitAsync(TimeSpan.FromSeconds(5));
        Ensure(!owners[^1].TryClaim(out _) && sources[^1].Consumptions == 0,
            "overflow keeps independent exact deadline and physical consumption semantics");
        owners[^1].Dispose();
        sources[^1].Publish(1, new InvalidOperationException("overflow late fault"), default);
        await sources[^1].Consumed.WaitAsync(TimeSpan.FromSeconds(5));

        for (var i = 0; i < count - 1; i++)
        {
            Ensure(!ready[i].IsCompleted, "overflow expiry must not complete shared registrations");
            sources[i].Publish(0, new InvalidOperationException(), default, value: i);
            await ready[i].WaitAsync(TimeSpan.FromSeconds(5));
            Ensure(owners[i].TryClaim(out var value) && value.GetValue<int>() == i &&
                sources[i].Consumptions == 1, "shared slot preserves the individual source result");
            owners[i].Dispose();
        }
        Ensure(clock.ActiveTimerCount == shardCount, "the overflow timer is disposed and all shared timers remain");
        scheduler.Dispose();
        Ensure(clock.ActiveTimerCount == 0, "the drained shared timer is released");
    }

    private static async Task VerifyCancellableOwnersAsync()
    {
        var clock = new ManualTimeProvider();
        var pool = new UnaryInterceptorDeadlineRace.RetainedPool(clock);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var done = pool.RentTyped(new ValueTask<int>(17), default);
        await done.WaitForSourceOrCancellationAsync(cancelled.Token, out var registration);
        Ensure(registration == default && done.TryClaim(out var value) && value == 17,
            "a completed physical source precedes an already-cancelled token");
        done.Dispose();

        var late = new PendingShortCircuitInterceptor(sourceBacked: true);
        var abandoned = pool.Rent(late.CreateInvocation(), default);
        await abandoned.WaitForSourceOrCancellationAsync(cancelled.Token, out registration);
        Ensure(registration == default && !abandoned.TryClaim(out _) && late.Consumptions == 0,
            "pre-cancellation of a pending wait leaves the physical source with its observer");
        abandoned.Dispose();
        late.Publish(1, new InvalidOperationException("late fault"), default);
        await late.Consumed.WaitAsync(TimeSpan.FromSeconds(5));
        Ensure(late.Consumptions == 1, "late errors are observed once after logical disposal");

        // A physical error already published before caller cancellation keeps its
        // original instance, including an OCE that carries a different token.
        foreach (var failure in new Exception[] { new InvalidOperationException(), new OperationCanceledException(cancelled.Token) })
        {
            using var outer = new CancellationTokenSource();
            var source = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var failed = pool.RentTyped(new ValueTask<int>(source.Task), default);
            var ready = failed.WaitForSourceOrCancellationAsync(outer.Token, out var binding);
            source.SetException(failure);
            await ready.AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            outer.Cancel();
            var detached = binding.Unregister();
            try
            {
                failed.TryClaim(out _, detached);
                throw new InvalidOperationException("caller cancellation replaced an already published source error");
            }
            catch (Exception error) when (ReferenceEquals(error, failure)) { }
        }

        const int count = UnaryInterceptorDeadlineRace.RetainedPool.Capacity + 2;
        var owners = new UnaryInterceptorDeadlineRace.Receipt<int>[count];
        var sources = new TaskCompletionSource<int>[count];
        var bindings = new CancellationTokenRegistration[count];
        var waits = new Task[count];
        using var previous = new CancellationTokenSource();
        using var racing = new CancellationTokenSource();
        using var following = new CancellationTokenSource();
        var stock = new HashSet<UnaryInterceptorDeadlineRace>();
        for (var wave = 0; wave < 4; wave++)
        {
            var token = wave == 0 ? previous.Token : wave == 1 ? racing.Token : following.Token;
            var hits = 0;
            for (var i = 0; i < count; i++)
            {
                sources[i] = new(TaskCreationOptions.RunContinuationsAsynchronously);
                owners[i] = pool.RentTyped(new ValueTask<int>(sources[i].Task), default);
                if (stock.Contains(owners[i])) hits++;
                waits[i] = owners[i].WaitForSourceOrCancellationAsync(token, out bindings[i]).AsTask();
                Ensure(!waits[i].IsCompleted, "all scalar registrations are live before publication");
            }

            if (wave == 1)
            {
                Ensure(hits == UnaryInterceptorDeadlineRace.RetainedPool.Capacity, "exactly the bounded successful stock is reusable");
                previous.Cancel();
                foreach (var wait in waits)
                    Ensure(!wait.IsCompleted, "old tokens cannot complete the next owner generation");
                sources[0].SetResult(0);
                await waits[0].WaitAsync(TimeSpan.FromSeconds(5));
                await Task.WhenAll(Task.Run(() => racing.Cancel()), Task.Run(() =>
                {
                    for (var i = 1; i < count - 1; i++) sources[i].SetResult(i);
                }));
                // Let the last physical source finish only after cancellation won.
                sources[^1].SetResult(count - 1);
            }
            else
            {
                if (wave == 2)
                    Ensure(hits == 0, "unconfirmed callback retirement cannot allow cross-generation reuse");
                if (wave == 3)
                    Ensure(hits == UnaryInterceptorDeadlineRace.RetainedPool.Capacity, "races do not consume any stock capacity");
                for (var i = 0; i < count; i++) sources[i].SetResult(i);
            }

            await Task.WhenAll(waits).WaitAsync(TimeSpan.FromSeconds(5));
            stock.Clear();
            for (var i = 0; i < count; i++)
            {
                var detached = bindings[i].Unregister();
                Ensure(detached == (wave != 1), "successful registrations detach; racing callbacks have already run");
                var claimed = owners[i].TryClaim(out value, detached);
                if (claimed) Ensure(value == i, "a successful physical claim retains its own value");
                if (wave != 1 || i == 0)
                    Ensure(claimed, "later cancellation cannot override a successful claim");
                if (wave == 1 && i == count - 1)
                    Ensure(!claimed, "late success cannot reverse a cancellation");
                Ensure(stock.Add(owners[i]), "each concurrent rental must be unique");
                owners[i].Dispose();
            }
        }
        Ensure(clock.CreatedTimerCount == 0, "a caller-only wait must not arm any timer");
    }

    private static async Task VerifyMixedDeadlineOwnersAsync()
    {
        const int shards = UnaryInterceptorDeadlineScheduler.DefaultShardCount;
        const int count = shards * UnaryInterceptorDeadlineScheduler.ShardCapacity;
        var clock = new ManualTimeProvider();
        using var scheduler = new UnaryInterceptorDeadlineScheduler(clock);
        var pool = new UnaryInterceptorDeadlineRace.RetainedPool(clock, scheduler);
        var owners = new UnaryInterceptorDeadlineRace.Receipt<int>[count];
        var sources = new TaskCompletionSource<int>[count];
        var waits = new Task[count];
        var deadline = RpcDeadline.Create(TimeSpan.FromSeconds(10), clock);
        for (var i = 0; i < count; i++)
        {
            sources[i] = new(TaskCreationOptions.RunContinuationsAsynchronously);
            owners[i] = pool.RentTyped(new ValueTask<int>(sources[i].Task), deadline);
            waits[i] = owners[i].WaitForReadyAsync().AsTask();
            Ensure(!waits[i].IsCompleted, "every typed lease is pending");
        }

        var legacy = new PendingShortCircuitInterceptor(sourceBacked: true);
        var early = RpcDeadline.Create(TimeSpan.FromSeconds(1), clock);
        var overflow = pool.Rent(legacy.CreateInvocation(), early);
        var oldWait = overflow.WaitForReadyAsync().AsTask();
        var extra = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var typedOverflow = pool.RentTyped(new ValueTask<int>(extra.Task), deadline);
        var extraWait = typedOverflow.WaitForReadyAsync().AsTask();
        Ensure(!oldWait.IsCompleted && !extraWait.IsCompleted && clock.CreatedTimerCount == shards + 2,
            "the shared stock is full and each shape has an independent fallback timer");

        clock.Advance(TimeSpan.FromSeconds(1));
        await oldWait.WaitAsync(TimeSpan.FromSeconds(5));
        Ensure(!overflow.TryClaim(out _) && legacy.Consumptions == 0 && !extraWait.IsCompleted,
            "legacy timeout cannot retire a typed lease or consume its own physical source");
        overflow.Dispose();
        extra.SetResult(37);
        await extraWait.WaitAsync(TimeSpan.FromSeconds(5));
        Ensure(typedOverflow.TryClaim(out var result) && result == 37, "the typed fallback succeeds");
        typedOverflow.Dispose();

        var fresh = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var next = pool.RentTyped(new ValueTask<int>(fresh.Task), deadline);
        Ensure(ReferenceEquals(next, typedOverflow), "only the successfully consumed owner is reusable");
        var nextWait = next.WaitForReadyAsync().AsTask();
        legacy.Publish(1, new InvalidOperationException("late legacy fault"), default);
        await legacy.Consumed.WaitAsync(TimeSpan.FromSeconds(5));
        Ensure(!nextWait.IsCompleted && legacy.Consumptions == 1, "the old fault stays with its own generation");
        fresh.SetResult(41);
        await nextWait.WaitAsync(TimeSpan.FromSeconds(5));
        Ensure(next.TryClaim(out var current) && current == 41, "renewed typed lease claims its own result");
        next.Dispose();

        for (var i = count - 1; i >= 0; --i)
            sources[i].SetResult(i);
        await Task.WhenAll(waits).WaitAsync(TimeSpan.FromSeconds(5));
        for (var i = 0; i < count; i++)
        {
            Ensure(owners[i].TryClaim(out var value) && value == i, "typed slots cannot exchange values");
            owners[i].Dispose();
        }

        // A full cache of scalars must neither miscast nor permanently exclude legacy calls.
        var first = pool.Rent(new(new SharpLinkClientInvocationResult(23)), deadline);
        await first.WaitForReadyAsync();
        Ensure(first.TryClaim(out var reply) && reply.GetValue<int>() == 23, "legacy owner survives mixed saturation");
        first.Dispose();
        var second = pool.Rent(new(new SharpLinkClientInvocationResult(29)), deadline);
        Ensure(ReferenceEquals(first, second), "a new shape can reclaim an idle slot in a full pool");
        await second.WaitForReadyAsync();
        Ensure(second.TryClaim(out reply) && reply.GetValue<int>() == 29, "the legacy lease is independent");
        second.Dispose();
        Ensure(clock.ActiveTimerCount == shards, "all private timers have drained");
        scheduler.Dispose();
        Ensure(clock.ActiveTimerCount == 0, "shared timers drain after mixed traffic");
        await VerifyDirectCombinedDeadlineAndCancellationAsync();
    }

    private sealed class SchedulerTestProvider : TimeProvider
    {
        private readonly ManualTimeProvider _clock = new();

        internal bool TimerCreatedWithFlowSuppressed { get; private set; }
        internal int CreatedTimerCount => _clock.CreatedTimerCount;
        internal int ActiveTimerCount => _clock.ActiveTimerCount;
        internal void Advance(TimeSpan elapsed) => _clock.Advance(elapsed);
        internal void AdvanceWithoutRunningTimers(TimeSpan elapsed) => _clock.AdvanceWithoutRunningTimers(elapsed);
        public override long TimestampFrequency => _clock.TimestampFrequency;
        public override long GetTimestamp() => _clock.GetTimestamp();
        public override DateTimeOffset GetUtcNow() => _clock.GetUtcNow();
        public override TimeZoneInfo LocalTimeZone => _clock.LocalTimeZone;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            TimerCreatedWithFlowSuppressed = ExecutionContext.IsFlowSuppressed();
            return _clock.CreateTimer(callback, state, dueTime, period);
        }
    }

    private sealed class DeferredDisposalProvider : TimeProvider
    {
        private readonly ManualTimeProvider _clock = new();

        internal DeferredTimer? FirstTimer { get; private set; }
        internal int ActiveTimerCount => _clock.ActiveTimerCount;
        public override long TimestampFrequency => _clock.TimestampFrequency;
        public override long GetTimestamp() => _clock.GetTimestamp();
        public override DateTimeOffset GetUtcNow() => _clock.GetUtcNow();
        public override TimeZoneInfo LocalTimeZone => _clock.LocalTimeZone;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new DeferredTimer(_clock.CreateTimer(callback, state, dueTime, period),
                callback, state, FirstTimer is null);
            FirstTimer ??= timer;
            return timer;
        }

        internal sealed class DeferredTimer(ITimer inner, TimerCallback callback, object? state, bool defer) : ITimer
        {
            private readonly TaskCompletionSource _disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private int _asyncDisposeCalls;

            internal int AsyncDisposeCalls => Volatile.Read(ref _asyncDisposeCalls);
            internal bool DisposalCompleted => _disposed.Task.IsCompleted;
            internal void FireQueuedCallback() => callback(state);
            internal void CompleteDisposal() => _disposed.TrySetResult();

            public bool Change(TimeSpan dueTime, TimeSpan period) => inner.Change(dueTime, period);
            public void Dispose() => inner.Dispose();

            public ValueTask DisposeAsync()
            {
                Interlocked.Increment(ref _asyncDisposeCalls);
                inner.Dispose();
                if (defer)
                    return new ValueTask(_disposed.Task);
                CompleteDisposal();
                return ValueTask.CompletedTask;
            }
        }
    }

    private static async Task VerifyPooledDeadlineObserverAsync()
    {
        var ambient = new AsyncLocal<string?> { Value = "caller" };
        var interceptor = new ObserverSequenceInterceptor(ambient);
        var transport = new TestClientTransportFactory();
        await using var client = ClientBuilderTestHelper.Build(transport, builder =>
        {
            builder.UseTimeProvider(TimeProvider.System);
            builder.UseRequestTimeout(TimeSpan.FromSeconds(30));
            builder.AddInterceptor(interceptor);
        });
        var inspector = (ISharpLinkClientDrainInspector)client;
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var fault = new InvalidOperationException("pooled observer failure");
        var invocations = new ValueTask<int>[4];

        // Complete multiple logical operations without consuming their public
        // results. The private deadline observer must still be consumed by
        // the chain exactly once; a later call cannot overwrite an old result.
        for (var i = 0; i < invocations.Length; i++)
        {
            var source = new PendingShortCircuitInterceptor(sourceBacked: true);
            interceptor.NextSource = source;
            ambient.Value = "caller-" + i;
            var expectedAmbient = ambient.Value;
            var invocation = invocations[i] = InvokeUnary(client, SharpLinkClient.PreparedBindingSite.Unprepared);
            Ensure(!invocation.IsCompleted && source.Calls == 1 &&
                ReferenceEquals(interceptor.ObservedAmbient, expectedAmbient) && ambient.Value == expectedAmbient,
                "async launch must restore caller context and suspend on the real interceptor source");

            var outcome = i == 1 ? 1 : i == 2 ? 2 : 0;
            source.Publish(outcome, fault, cancellation.Token, value: 101 + i);
            var started = Stopwatch.GetTimestamp();
            while (!invocation.IsCompleted || inspector.ActiveCallCount != 0)
            {
                if (Stopwatch.GetElapsedTime(started) >= TimeSpan.FromSeconds(5))
                    throw new TimeoutException("private observer did not complete before public consumption");
                await Task.Delay(1);
            }

            Ensure(source.Consumptions == 1 && ambient.Value == expectedAmbient,
                "logical completion consumes the physical source once without changing caller context");
            var context = interceptor.LastContext ?? throw new InvalidOperationException("missing context");
            Ensure(context.Status == (outcome == 0 ? SharpLinkInvocationStatus.Succeeded :
                outcome == 1 ? SharpLinkInvocationStatus.Failed : SharpLinkInvocationStatus.Cancelled),
                "the outer chain records the original terminal status before public consumption");
        }

        // Consume in reverse order, after the private observer has been able
        // to reuse its state on intervening calls.
        for (var i = invocations.Length - 1; i >= 0; i--)
        {
            int? result = null;
            Exception? error = null;
            try { result = await invocations[i].ConfigureAwait(false); }
            catch (Exception exception) { error = exception; }

            Ensure(i switch
            {
                1 => ReferenceEquals(error, fault),
                2 => error is OperationCanceledException canceled &&
                    canceled.CancellationToken == cancellation.Token,
                _ => error is null && result == 101 + i,
            }, "delayed public consumption preserves each original outcome");
        }
        Ensure(inspector.ActiveCallCount == 0 && client.ClusterState == SharpLinkClusterState.Inactive,
            "all logical calls drain without a physical connection");
    }

    private static async Task VerifyTypedChainPoolingBoundariesAsync()
    {
        var clock = TimeProvider.System;
        var deadline = RpcDeadline.Create(TimeSpan.FromSeconds(30), clock);
        Ensure(SharpLinkClient.CanPoolUnaryInterceptorChain<RpcEmptyRequest, int>(deadline, clock),
            "noncollectible timed System Unary is eligible for the pooled typed chain");
        var customClock = new ManualTimeProvider();
        Ensure(!SharpLinkClient.CanPoolUnaryInterceptorChain<RpcEmptyRequest, int>(default, clock) &&
            !SharpLinkClient.CanPoolUnaryInterceptorChain<RpcEmptyRequest, int>(
                RpcDeadline.Create(TimeSpan.FromSeconds(30), customClock), customClock),
            "untimed and custom-clock paths stay on the ordinary builder");

        // An actual collectible response and request type must select the
        // fallback; a suspended local RPC verifies the response path without
        // creating a transport or registering a codec in a global cache.
        var assembly = AssemblyBuilder.DefineDynamicAssembly(
            new AssemblyName("SharpLink.TypedChain.CollectibleProbe"), AssemblyBuilderAccess.RunAndCollect);
        var type = assembly.DefineDynamicModule("Probe")
            .DefineType("CollectibleResponse", TypeAttributes.Public | TypeAttributes.Class)
            .CreateType()!;
        Ensure(type.IsCollectible, "the probe must use an actual collectible type");
        var probe = typeof(SharpLinkClientInterceptorDeadlineTests).GetMethod(
            nameof(VerifyCollectibleTypedChainAsync), BindingFlags.NonPublic | BindingFlags.Static)!;
        await (Task)probe.MakeGenericMethod(type).Invoke(null, null)!;

        var interceptor = new CompletedTypedChainInterceptor();
        var transport = new TestClientTransportFactory();
        await using var client = ClientBuilderTestHelper.Build(transport, builder =>
        {
            builder.UseTimeProvider(TimeProvider.System);
            builder.UseRequestTimeout(TimeSpan.FromSeconds(30));
            builder.AddInterceptor(interceptor);
        });
        var inspector = (ISharpLinkClientDrainInspector)client;
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var fault = new InvalidOperationException("completed typed chain fault");
        // Exercise success, completed failure and completed cancellation before
        // the internal consumer is selected. Every logical count must drain
        // even while the public ValueTask is deliberately left unconsumed.
        var results = new ValueTask<int>[6];
        for (var i = 0; i < results.Length; i++)
        {
            interceptor.Outcome = i % 3 == 0
                ? ValueTask.FromResult(new SharpLinkClientInvocationResult(201 + i))
                : i % 3 == 1
                    ? ValueTask.FromException<SharpLinkClientInvocationResult>(fault)
                    : ValueTask.FromCanceled<SharpLinkClientInvocationResult>(cancellation.Token);
            results[i] = InvokeUnary(client, SharpLinkClient.PreparedBindingSite.Unprepared);
            Ensure(results[i].IsCompleted && inspector.ActiveCallCount == 0,
                "an already terminal chain must complete logical ownership before public consumption");
        }

        for (var i = results.Length - 1; i >= 0; i--)
        {
            Exception? error = null;
            int? value = null;
            try { value = await results[i].ConfigureAwait(false); }
            catch (Exception exception) { error = exception; }
            Ensure((i % 3) switch
            {
                0 => error is null && value == 201 + i,
                1 => ReferenceEquals(error, fault),
                _ => error is OperationCanceledException canceled &&
                    canceled.CancellationToken == cancellation.Token,
            }, "the completed chain preserves its exact outcome after other calls");
        }
        Ensure(interceptor.Calls == results.Length && inspector.ActiveCallCount == 0 &&
            client.ClusterState == SharpLinkClusterState.Inactive, "completed short circuits drain once");
    }

    private static async Task VerifyCollectibleTypedChainAsync<T>()
    {
        var clock = TimeProvider.System;
        var deadline = RpcDeadline.Create(TimeSpan.FromSeconds(30), clock);
        Ensure(typeof(T).IsCollectible &&
            !SharpLinkClient.CanPoolUnaryInterceptorChain<RpcEmptyRequest, T>(deadline, clock) &&
            !SharpLinkClient.CanPoolUnaryInterceptorChain<T, int>(deadline, clock),
            "collectible request and response types must both select the ordinary builder");
        var source = new TaskCompletionSource<SharpLinkClientInvocationResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var interceptor = new CompletedTypedChainInterceptor
        {
            Outcome = new ValueTask<SharpLinkClientInvocationResult>(source.Task),
        };
        var transport = new TestClientTransportFactory();
        await using var client = ClientBuilderTestHelper.Build(transport, builder =>
        {
            builder.UseTimeProvider(clock);
            builder.UseRequestTimeout(TimeSpan.FromSeconds(30));
            builder.AddInterceptor(interceptor);
        });
        var request = default(RpcEmptyRequest);
        var expected = Activator.CreateInstance<T>();
        var invocation = client.InvokeUnary(SMethod, in request, RpcEmptyRequestCodec.Instance,
            new ShortCircuitCodec<T>(), metadata: null, cancellationToken: default,
            SharpLinkClient.PreparedBindingSite.Unprepared);
        try
        {
            Ensure(!invocation.IsCompleted && interceptor.Calls == 1,
                "the collectible typed chain must actually suspend");
        }
        finally
        {
            source.TrySetResult(new SharpLinkClientInvocationResult(expected));
        }
        var value = await invocation.AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Ensure(ReferenceEquals(value, expected) && ((ISharpLinkClientDrainInspector)client).ActiveCallCount == 0 &&
            client.ClusterState == SharpLinkClusterState.Inactive,
            "the collectible fallback returns its original response and drains without transport");
    }

    private sealed class ShortCircuitCodec<T> : IRpcCodec<T>
    {
        public void Serialize(in T value, IBufferWriter<byte> buffer)
            => throw new InvalidOperationException("short circuit must not serialize");

        public T? Deserialize(in ReadOnlySequence<byte> buffer)
            => throw new InvalidOperationException("short circuit must not deserialize");
    }

    private sealed class CompletedTypedChainInterceptor : ISharpLinkClientInterceptor
    {
        internal ValueTask<SharpLinkClientInvocationResult> Outcome;
        internal int Calls;

        public ValueTask<SharpLinkClientInvocationResult> InvokeAsync(
            SharpLinkClientInvocationContext context, SharpLinkClientInvocationDelegate next)
        {
            Calls++;
            return Outcome;
        }
    }

    private sealed class ObserverSequenceInterceptor(AsyncLocal<string?> ambient) : ISharpLinkClientInterceptor
    {
        internal PendingShortCircuitInterceptor? NextSource;
        internal SharpLinkClientInvocationContext? LastContext;
        internal string? ObservedAmbient;

        public ValueTask<SharpLinkClientInvocationResult> InvokeAsync(
            SharpLinkClientInvocationContext context, SharpLinkClientInvocationDelegate next)
        {
            ObservedAmbient = ambient.Value;
            ambient.Value = "interceptor";
            LastContext = context;
            var source = NextSource ?? throw new InvalidOperationException("missing source");
            NextSource = null;
            return source.InvokeAsync(context, next);
        }
    }
}
