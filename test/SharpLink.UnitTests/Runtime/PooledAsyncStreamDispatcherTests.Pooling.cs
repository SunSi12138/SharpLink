using System.Runtime.CompilerServices;

namespace SharpLink.UnitTests.Runtime;

public partial class PooledAsyncStreamDispatcherTests
{
    [Test]
    public void PoolShouldRetainAtMost1024DispatchersAfterBurst()
    {
        PooledAsyncStreamDispatcher<ReferenceItem>.ClearPoolForTests();
        var discarded = FillPoolAndReturnDiscardedReference();

        Ensure(PooledAsyncStreamDispatcher<ReferenceItem>.RetainedCountForTests == 1024,
            "pool retention must be bounded after a 10,000-stream burst");
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Ensure(!discarded.IsAlive, "dispatchers above the retention cap must remain collectible");
        PooledAsyncStreamDispatcher<ReferenceItem>.ClearPoolForTests();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference FillPoolAndReturnDiscardedReference()
    {
        var codec = new ReferenceItemCodec();
        var dispatchers = new PooledAsyncStreamDispatcher<ReferenceItem>[10_000];
        for (var index = 0; index < dispatchers.Length; index++)
            dispatchers[index] = PooledAsyncStreamDispatcher<ReferenceItem>.Rent(default, codec);

        for (var index = 0; index < dispatchers.Length; index++)
        {
            dispatchers[index].Complete(exception: null);
            dispatchers[index].DisposeAsync().GetAwaiter().GetResult();
        }

        var discarded = new WeakReference(dispatchers[^1]);
        Array.Clear(dispatchers);
        return discarded;
    }

    [Test]
    public async Task LargeBufferShouldShrinkAndClearReferencesBeforePooling()
    {
        PooledAsyncStreamDispatcher<ReferenceItem>.ClearPoolForTests();
        var dispatcher = PooledAsyncStreamDispatcher<ReferenceItem>.Rent(
            default,
            new ReferenceItemCodec());
        for (var index = 0; index < 300; index++)
            await dispatcher.DispatchAsync(Payload);

        Ensure(dispatcher.BufferCapacityForTests > 256, "test must grow the receive buffer");
        dispatcher.Complete(exception: null);
        await dispatcher.DisposeAsync();

        Ensure(dispatcher.BufferCapacityForTests == 16,
            "buffers larger than 256 elements must shrink before pool retention");
        Ensure(!dispatcher.HasRetainedReferencesForTests,
            "pooled dispatcher must not retain decoded items or lease callbacks");
        PooledAsyncStreamDispatcher<ReferenceItem>.ClearPoolForTests();
    }

    [Test]
    public async Task PoolReturnShouldClearCodecCallbacksAndCancellationRegistration()
    {
        PooledAsyncStreamDispatcher<ReferenceItem>.ClearPoolForTests();
        using var cancellation = new CancellationTokenSource();
        var marker = new object();
        var codec = new ReferenceItemCodec(marker);
        var dispatcher = PooledAsyncStreamDispatcher<ReferenceItem>.Rent(cancellation.Token, codec);
        dispatcher.SetBytesConsumedCallback((_, _, _) => GC.KeepAlive(marker), 1, 2);
        dispatcher.SetConsumerAbandonedCallback(_ => GC.KeepAlive(marker), 1);
        _ = dispatcher.GetAsyncEnumerator();
        await dispatcher.DispatchAsync(Payload);

        dispatcher.Complete(exception: null);
        await dispatcher.DisposeAsync();

        Ensure(!dispatcher.HasRetainedReferencesForTests,
            "codec, callbacks, cancellation registration and decoded items must be cleared");
        cancellation.Cancel();
        PooledAsyncStreamDispatcher<ReferenceItem>.ClearPoolForTests();
    }

    [Test]
    public async Task PoolReturnShouldReleaseCompletedWaitContinuationFromCollectibleLoadContext()
    {
        PooledAsyncStreamDispatcher<ReferenceItem>.ClearPoolForTests();
        var references = await CompleteCollectibleWaitContinuationAndReturnToPoolAsync();

        for (var attempt = 0;
             attempt < 12 && (references.Owner.IsAlive || references.LoadContext.IsAlive);
             attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            await Task.Yield();
        }

        Ensure(PooledAsyncStreamDispatcher<ReferenceItem>.RetainedCountForTests == 1,
            "the exercised dispatcher must remain a static pool root during collection");
        Ensure(!references.Owner.IsAlive && !references.LoadContext.IsAlive,
            "a pooled dispatcher must clear completed wait continuation state before retaining itself");
        PooledAsyncStreamDispatcher<ReferenceItem>.ClearPoolForTests();
    }

    [Test]
    public async Task SignaledUnconsumedWaitTokenShouldBlockPoolReturnAndCrossGenerationReuse()
    {
        PooledAsyncStreamDispatcher<ReferenceItem>.ClearPoolForTests();
        var first = PooledAsyncStreamDispatcher<ReferenceItem>.Rent(
            default,
            new ReferenceItemCodec());
        var wait = CreateDirectWait(first);
        using var continuationEntered = new ManualResetEventSlim();
        using var releaseContinuation = new ManualResetEventSlim();
        var continuationCompleted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        wait.GetAwaiter().OnCompleted(() =>
        {
            continuationEntered.Set();
            releaseContinuation.Wait();
            _ = wait.GetAwaiter().GetResult();
            continuationCompleted.TrySetResult();
        });

        first.Complete(exception: null);
        Ensure(continuationEntered.Wait(RaceCoordinationTimeout),
            "the signaled continuation must be queued before disposal");
        await first.DisposeAsync();
        Ensure(PooledAsyncStreamDispatcher<ReferenceItem>.RetainedCountForTests == 0,
            "a signaled but unconsumed wait token must keep its dispatcher out of the pool");

        var second = PooledAsyncStreamDispatcher<ReferenceItem>.Rent(
            default,
            new ReferenceItemCodec());
        Ensure(!ReferenceEquals(first, second),
            "a later Rent must not reuse a dispatcher whose previous token is still unconsumed");

        releaseContinuation.Set();
        await continuationCompleted.Task.WaitAsync(RaceCoordinationTimeout);
        Ensure(PooledAsyncStreamDispatcher<ReferenceItem>.RetainedCountForTests == 1,
            "consuming the old token must make the terminal old generation eligible for return");
        second.Complete(exception: null);
        await second.DisposeAsync();
        PooledAsyncStreamDispatcher<ReferenceItem>.ClearPoolForTests();
    }

    [Test]
    public async Task LateConsumerWaitAcquireShouldRejectReturnedAndRentedGeneration()
    {
        PooledAsyncStreamDispatcher<ReferenceItem>.ClearPoolForTests();
        var first = PooledAsyncStreamDispatcher<ReferenceItem>.Rent(default, new ReferenceItemCodec());
        PooledAsyncStreamDispatcher<ReferenceItem>? current = first;
        var oldEnumerator = first.GetAsyncEnumerator();
        using var acquireEntered = new ManualResetEventSlim();
        using var releaseAcquire = new ManualResetEventSlim();
        first.SetBeforeConsumerWaitOwnerAcquireForTests(() =>
        {
            acquireEntered.Set();
            releaseAcquire.Wait();
        });
        var oldMove = LongRunningTestWorker.RunAsync(() => oldEnumerator.MoveNextAsync().AsTask());
        try
        {
            Ensure(acquireEntered.Wait(RaceCoordinationTimeout),
                "the old MoveNext must pause after reading old-generation state and before acquiring its wait owner");
            first.Complete(exception: null);
            await first.DisposeAsync();
            current = null;
            var retained = PooledAsyncStreamDispatcher<ReferenceItem>.RetainedCountForTests;
            Ensure(retained == 1,
                $"the old lease must return before its deliberately late owner increment (retained={retained})");
            var second = PooledAsyncStreamDispatcher<ReferenceItem>.Rent(default, new ReferenceItemCodec());
            current = second;
            Ensure(ReferenceEquals(first, second), "the test must rent the same dispatcher as a new generation");
            var newEnumerator = second.GetAsyncEnumerator();
            await second.DispatchAsync(Payload);

            releaseAcquire.Set();
            var oldFailure = await CaptureFailureAsync(oldMove.WaitAsync(RaceCoordinationTimeout));
            Ensure(oldFailure is ObjectDisposedException,
                "a late old-generation wait owner must fail before it can wait on or read the new lease");
            Ensure(await newEnumerator.MoveNextAsync() && newEnumerator.Current is not null,
                "the stale owner rollback must leave the new generation item and Current intact");

            second.Complete(exception: null);
            await newEnumerator.DisposeAsync();
            current = null;
            retained = PooledAsyncStreamDispatcher<ReferenceItem>.RetainedCountForTests;
            Ensure(retained == 1,
                $"the stale count must be balanced so the new terminal lease can still return (retained={retained})");
        }
        finally
        {
            // If acquisition never reached its fence, make the pending read terminal before joining it.
            current?.Complete(exception: null);
            releaseAcquire.Set();
            await LongRunningTestWorker.JoinAsync(oldMove, RaceCoordinationTimeout);
            if (current is not null)
                await current.DisposeAsync();
            PooledAsyncStreamDispatcher<ReferenceItem>.ClearPoolForTests();
        }
    }

    [Test]
    public async Task LateProducerAcquireShouldRejectAReturnedLeaseBeforeRerent()
    {
        PooledAsyncStreamDispatcher<ReferenceItem>.ClearPoolForTests();
        var first = PooledAsyncStreamDispatcher<ReferenceItem>.Rent(
            default,
            new ReferenceItemCodec());
        using var acquireEntered = new ManualResetEventSlim();
        using var releaseAcquire = new ManualResetEventSlim();
        first.SetBeforeProducerOperationAcquireForTests(() =>
        {
            acquireEntered.Set();
            releaseAcquire.Wait();
        });
        var oldDispatch = Task.Run(async () => await first.DispatchAsync(Payload));
        Ensure(acquireEntered.Wait(RaceCoordinationTimeout),
            "the old dispatch must pause after reading Active and before acquiring producer ownership");

        first.Complete(exception: null);
        await first.DisposeAsync();
        Ensure(PooledAsyncStreamDispatcher<ReferenceItem>.RetainedCountForTests == 1,
            "the old lease must enter the pool while the deliberately late producer has no ownership");

        releaseAcquire.Set();
        var oldFailure = await CaptureFailureAsync(oldDispatch.WaitAsync(RaceCoordinationTimeout));
#if DEBUG
        Ensure(oldFailure is ObjectDisposedException,
            "a producer that increments after Returned must be rejected as an old lease");
#else
        Ensure(oldFailure is null,
            "Release builds must silently discard a producer that increments after Returned");
#endif

        var second = PooledAsyncStreamDispatcher<ReferenceItem>.Rent(
            default,
            new ReferenceItemCodec());
        Ensure(ReferenceEquals(first, second),
            "the returned instance must remain reusable after balancing the stale producer increment");
        second.Complete(exception: null);
        await second.DisposeAsync();
        Ensure(PooledAsyncStreamDispatcher<ReferenceItem>.RetainedCountForTests == 1,
            "the rejected producer must not strand the later lease outside the pool");
        PooledAsyncStreamDispatcher<ReferenceItem>.ClearPoolForTests();
    }

    [Test]
    public async Task LateProducerAcquireShouldNotPolluteARentedGeneration()
    {
        PooledAsyncStreamDispatcher<ReferenceItem>.ClearPoolForTests();
        var first = PooledAsyncStreamDispatcher<ReferenceItem>.Rent(
            default,
            new ReferenceItemCodec());
        using var acquireEntered = new ManualResetEventSlim();
        using var releaseAcquire = new ManualResetEventSlim();
        first.SetBeforeProducerOperationAcquireForTests(() =>
        {
            acquireEntered.Set();
            releaseAcquire.Wait();
        });
        var oldDispatch = Task.Run(async () => await first.DispatchAsync(Payload));
        Ensure(acquireEntered.Wait(RaceCoordinationTimeout),
            "the old dispatch must pause before its producer increment");

        first.Complete(exception: null);
        await first.DisposeAsync();
        var second = PooledAsyncStreamDispatcher<ReferenceItem>.Rent(
            default,
            new ReferenceItemCodec());
        Ensure(ReferenceEquals(first, second),
            "the test must rent the same dispatcher as a new generation before releasing the old producer");
        var newEnumerator = second.GetAsyncEnumerator();

        releaseAcquire.Set();
        var oldFailure = await CaptureFailureAsync(oldDispatch.WaitAsync(RaceCoordinationTimeout));
#if DEBUG
        Ensure(oldFailure is ObjectDisposedException,
            "a late producer from the old generation must be rejected after rerent");
#else
        Ensure(oldFailure is null,
            "Release builds must silently discard a late producer from the old generation");
#endif

        await second.DispatchAsync(Payload);
        second.Complete(exception: null);
        Ensure(await newEnumerator.MoveNextAsync() && newEnumerator.Current is not null,
            "the old producer rollback must not corrupt the new generation item or Current");
        Ensure(!await newEnumerator.MoveNextAsync(),
            "the new generation must contain exactly its own item");
        await newEnumerator.DisposeAsync();
        Ensure(PooledAsyncStreamDispatcher<ReferenceItem>.RetainedCountForTests == 1,
            "balancing the stale producer count must leave the new terminal lease returnable");
        PooledAsyncStreamDispatcher<ReferenceItem>.ClearPoolForTests();
    }

    [Test]
    public async Task FinalReturnCheckShouldRejectProducersStillOwnedAfterTheReturnPrecheck()
    {
        PooledAsyncStreamDispatcher<ReferenceItem>.ClearPoolForTests();
        using var producerAcquireEntered = new CountdownEvent(2);
        using var releaseProducerAcquire = new ManualResetEventSlim();
        using var producerDecodeEntered = new CountdownEvent(2);
        using var releaseProducerDecode = new ManualResetEventSlim();
        using var returnPrecheckPassed = new ManualResetEventSlim();
        using var allowReturnTransition = new ManualResetEventSlim();
        using var returnedStatePublished = new ManualResetEventSlim();
        using var allowFinalOwnerCheck = new ManualResetEventSlim();
        var first = PooledAsyncStreamDispatcher<ReferenceItem>.Rent(
            default,
            new ReferenceItemCodec(
                marker: null,
                beforeDeserialize: () =>
                {
                    producerDecodeEntered.Signal();
                    releaseProducerDecode.Wait();
                }));
        first.SetBeforeProducerOperationAcquireForTests(() =>
        {
            producerAcquireEntered.Signal();
            releaseProducerAcquire.Wait();
        });
        first.SetBeforeReturnTransitionForTests(() =>
        {
            returnPrecheckPassed.Set();
            allowReturnTransition.Wait();
        });
        first.SetAfterReturnTransitionForTests(() =>
        {
            returnedStatePublished.Set();
            allowFinalOwnerCheck.Wait();
        });

        var producers = new[]
        {
            LongRunningTestWorker.RunAsync(() => first.DispatchAsync(Payload).AsTask()),
            LongRunningTestWorker.RunAsync(() => first.DispatchAsync(Payload).AsTask())
        };
        Task? disposing = null;
        PooledAsyncStreamDispatcher<ReferenceItem>? independent = null;
        PooledAsyncStreamDispatcher<ReferenceItem>? reused = null;
        try
        {
            Ensure(producerAcquireEntered.Wait(RaceCoordinationTimeout),
                "both producers must read Active before disposal and pause before their owner increments");
            disposing = LongRunningTestWorker.RunAsync(() => first.DisposeAsync().AsTask());
            Ensure(returnPrecheckPassed.Wait(RaceCoordinationTimeout),
                "pool return must pass its zero-owner precheck before the producers acquire");

            releaseProducerAcquire.Set();
            Ensure(producerDecodeEntered.Wait(RaceCoordinationTimeout),
                "both producers must acquire the Disposing generation before the return CAS");
            allowReturnTransition.Set();
            Ensure(returnedStatePublished.Wait(RaceCoordinationTimeout),
                "return must pause after publishing Returned and before its final owner check");

            // Keep both producer owners inside Deserialize while the final check executes. Removing
            // the post-CAS owner check would pool and expose this exact instance here.
            allowFinalOwnerCheck.Set();
            await disposing.WaitAsync(RaceCoordinationTimeout);
            Ensure(PooledAsyncStreamDispatcher<ReferenceItem>.RetainedCountForTests == 0,
                "the final check must roll Returned back while producer owners are still active");
            independent = PooledAsyncStreamDispatcher<ReferenceItem>.Rent(
                default,
                new ReferenceItemCodec());
            Ensure(!ReferenceEquals(first, independent),
                "Rent must not expose a dispatcher whose producer still owns the old generation");

            releaseProducerDecode.Set();
            await Task.WhenAll(producers).WaitAsync(RaceCoordinationTimeout);
            Ensure(PooledAsyncStreamDispatcher<ReferenceItem>.RetainedCountForTests == 1,
                "the last producer releases must retry and return the old generation exactly once");

            reused = PooledAsyncStreamDispatcher<ReferenceItem>.Rent(
                default,
                new ReferenceItemCodec());
            Ensure(ReferenceEquals(first, reused),
                "the balanced old generation must become reusable only after every producer releases");
            var newEnumerator = reused.GetAsyncEnumerator();
            await reused.DispatchAsync(Payload);
            reused.Complete(exception: null);
            Ensure(await newEnumerator.MoveNextAsync() && newEnumerator.Current is not null,
                "the reused generation must preserve its own item and Current");
            Ensure(!await newEnumerator.MoveNextAsync(),
                "the reused generation must not receive a stale producer item");
            await newEnumerator.DisposeAsync();

            independent.Complete(exception: null);
            await independent.DisposeAsync();
            Ensure(PooledAsyncStreamDispatcher<ReferenceItem>.RetainedCountForTests == 2,
                "both independent terminal generations must return exactly once");
        }
        finally
        {
            releaseProducerAcquire.Set();
            allowReturnTransition.Set();
            allowFinalOwnerCheck.Set();
            releaseProducerDecode.Set();
            for (var index = 0; index < producers.Length; index++)
                await LongRunningTestWorker.JoinAsync(producers[index], RaceCoordinationTimeout);
            if (disposing is not null)
                await LongRunningTestWorker.JoinAsync(disposing, RaceCoordinationTimeout);
            if (reused is not null)
            {
                reused.Complete(exception: null);
                await reused.DisposeAsync();
            }
            if (independent is not null && !ReferenceEquals(independent, reused))
            {
                independent.Complete(exception: null);
                await independent.DisposeAsync();
            }
            PooledAsyncStreamDispatcher<ReferenceItem>.ClearPoolForTests();
        }
    }

    [Test]
    public async Task FinalReturnCheckShouldRejectAConsumerAcquiredAfterTheReturnPrecheck()
    {
        PooledAsyncStreamDispatcher<ReferenceItem>.ClearPoolForTests();
        var first = PooledAsyncStreamDispatcher<ReferenceItem>.Rent(
            default,
            new ReferenceItemCodec());
        var enumerator = first.GetAsyncEnumerator();
        using var consumerAcquireEntered = new ManualResetEventSlim();
        using var releaseConsumerAcquire = new ManualResetEventSlim();
        using var consumerResultRead = new ManualResetEventSlim();
        using var releaseOuterContinuation = new ManualResetEventSlim();
        using var returnPrecheckPassed = new ManualResetEventSlim();
        using var allowReturnTransition = new ManualResetEventSlim();
        first.SetBeforeConsumerWaitOwnerAcquireForTests(() =>
        {
            consumerAcquireEntered.Set();
            releaseConsumerAcquire.Wait();
        });
        first.SetAfterConsumerWaitResultForTests(() =>
        {
            consumerResultRead.Set();
            releaseOuterContinuation.Wait();
        });
        first.SetBeforeReturnTransitionForTests(() =>
        {
            returnPrecheckPassed.Set();
            allowReturnTransition.Wait();
        });

        var move = LongRunningTestWorker.RunAsync(() => enumerator.MoveNextAsync().AsTask());
        Task? disposing = null;
        PooledAsyncStreamDispatcher<ReferenceItem>? independent = null;
        PooledAsyncStreamDispatcher<ReferenceItem>? reused = null;
        try
        {
            Ensure(consumerAcquireEntered.Wait(RaceCoordinationTimeout),
                "MoveNext must read Active and pause before taking consumer ownership");
            disposing = LongRunningTestWorker.RunAsync(() => first.DisposeAsync().AsTask());
            Ensure(returnPrecheckPassed.Wait(RaceCoordinationTimeout),
                "return must pass its zero-consumer precheck before MoveNext acquires");

            releaseConsumerAcquire.Set();
            Ensure(consumerResultRead.Wait(RaceCoordinationTimeout),
                "MoveNext must own the Disposing generation through its outer terminal-state read");
            allowReturnTransition.Set();
            await disposing.WaitAsync(RaceCoordinationTimeout);
            Ensure(PooledAsyncStreamDispatcher<ReferenceItem>.RetainedCountForTests == 0,
                "the final check must roll Returned back while the consumer owner is active");
            independent = PooledAsyncStreamDispatcher<ReferenceItem>.Rent(
                default,
                new ReferenceItemCodec());
            Ensure(!ReferenceEquals(first, independent),
                "Rent must not expose the dispatcher before MoveNext releases its outer owner");

            releaseOuterContinuation.Set();
            var failure = await CaptureFailureAsync(move.WaitAsync(RaceCoordinationTimeout));
            Ensure(failure is OperationCanceledException,
                "the old MoveNext must observe its original consumer-disposal terminal state");
            Ensure(PooledAsyncStreamDispatcher<ReferenceItem>.RetainedCountForTests == 1,
                "MoveNext finally must retry return after releasing the last consumer owner");

            reused = PooledAsyncStreamDispatcher<ReferenceItem>.Rent(
                default,
                new ReferenceItemCodec());
            Ensure(ReferenceEquals(first, reused),
                "the exact old dispatcher must become reusable after the consumer releases");
            reused.Complete(exception: null);
            await reused.DisposeAsync();
            independent.Complete(exception: null);
            await independent.DisposeAsync();
        }
        finally
        {
            releaseConsumerAcquire.Set();
            allowReturnTransition.Set();
            releaseOuterContinuation.Set();
            await LongRunningTestWorker.JoinAsync(move, RaceCoordinationTimeout);
            if (disposing is not null)
                await LongRunningTestWorker.JoinAsync(disposing, RaceCoordinationTimeout);
            if (reused is not null)
            {
                reused.Complete(exception: null);
                await reused.DisposeAsync();
            }
            if (independent is not null && !ReferenceEquals(independent, reused))
            {
                independent.Complete(exception: null);
                await independent.DisposeAsync();
            }
            PooledAsyncStreamDispatcher<ReferenceItem>.ClearPoolForTests();
        }
    }

    [Test]
    public async Task RealMoveNextWaitOwnerShouldPreserveTerminalStateUntilOuterContinuationCompletes()
    {
        await AssertPausedMoveNextOwnerAsync(PausedMoveNextOutcome.RemoteCompletion);
        await AssertPausedMoveNextOwnerAsync(PausedMoveNextOutcome.RemoteError);
        await AssertPausedMoveNextOwnerAsync(PausedMoveNextOutcome.Cancellation);
    }

    [Test]
    public async Task PoolReturnShouldClearActiveSegmentWhenFreeSegmentStackIsEmpty()
    {
        PooledAsyncStreamDispatcher<ReferenceItem>.ClearPoolForTests();
        var dispatcher = PooledAsyncStreamDispatcher<ReferenceItem>.Rent(
            default,
            new ReferenceItemCodec());
        var enumerator = dispatcher.GetAsyncEnumerator();

        await dispatcher.DispatchAsync(Payload);
        Ensure(await enumerator.MoveNextAsync(), "the active-segment item must be consumable");
        Ensure(IsFreeSegmentStackEmpty(dispatcher),
            "a one-item stream must not create a recycled free segment");

        // TryDequeue clears consumed slots, so seed stale state to exercise the pool cleanup itself.
        var activeSegment = GetPrivateField(dispatcher, "_consumerSegment");
        SeedStaleSegmentState(activeSegment);

        dispatcher.Complete(exception: null);
        await enumerator.DisposeAsync();

        EnsureSegmentStateWasCleared(activeSegment, "the active segment");
        Ensure(!dispatcher.HasRetainedReferencesForTests,
            "pooling with an empty free-segment stack must not retain a stale item");
        PooledAsyncStreamDispatcher<ReferenceItem>.ClearPoolForTests();
    }

    [Test]
    public async Task PoolReturnShouldClearAndRecycleFreeSegmentsWhenStackIsNonempty()
    {
        PooledAsyncStreamDispatcher<ReferenceItem>.ClearPoolForTests();
        var dispatcher = PooledAsyncStreamDispatcher<ReferenceItem>.Rent(
            default,
            new ReferenceItemCodec());
        var enumerator = dispatcher.GetAsyncEnumerator();
        for (var index = 0; index < 17; index++)
            await dispatcher.DispatchAsync(Payload);
        for (var index = 0; index < 17; index++)
            Ensure(await enumerator.MoveNextAsync(), $"item {index} must be consumable");

        var recycledSegment = GetOnlyFreeSegment(dispatcher);
        // TryDequeue clears consumed slots, so seed stale state to exercise the pool cleanup itself.
        SeedStaleSegmentState(recycledSegment);

        dispatcher.Complete(exception: null);
        await enumerator.DisposeAsync();

        EnsureSegmentStateWasCleared(recycledSegment, "the recycled free segment");
        Ensure(!dispatcher.HasRetainedReferencesForTests,
            "pooling with recycled free segments must not retain a stale item");

        var reused = PooledAsyncStreamDispatcher<ReferenceItem>.Rent(
            default,
            new ReferenceItemCodec());
        Ensure(ReferenceEquals(dispatcher, reused),
            "the test must rent the dispatcher that owns the cleared recycled segment");
        var reusedEnumerator = reused.GetAsyncEnumerator();
        for (var index = 0; index < 33; index++)
            await reused.DispatchAsync(Payload);
        reused.Complete(exception: null);

        var received = 0;
        while (await reusedEnumerator.MoveNextAsync())
            received++;
        await reusedEnumerator.DisposeAsync();

        Ensure(received == 33,
            "the next lease must safely reuse every cleared free segment");
        PooledAsyncStreamDispatcher<ReferenceItem>.ClearPoolForTests();
    }

    [Test]
    public async Task PoolReturnShouldClearAndRecycleEveryFreeSegmentWhenStackIsNonempty()
    {
        const int FirstLeaseItemCount = 49;
        const int ReusedLeaseItemCount = 112;

        PooledAsyncStreamDispatcher<ReferenceItem>.ClearPoolForTests();
        var dispatcher = PooledAsyncStreamDispatcher<ReferenceItem>.Rent(
            default,
            new ReferenceItemCodec());
        var enumerator = dispatcher.GetAsyncEnumerator();
        for (var index = 0; index < FirstLeaseItemCount; index++)
            await dispatcher.DispatchAsync(Payload);
        for (var index = 0; index < FirstLeaseItemCount; index++)
            Ensure(await enumerator.MoveNextAsync(), $"item {index} must be consumable");

        var recycledSegments = GetFreeSegments(dispatcher);
        Ensure(recycledSegments.Length == 2,
            "49 items must recycle the initial 16-slot and the next 32-slot segments");
        foreach (var recycledSegment in recycledSegments)
            SeedStaleSegmentState(recycledSegment);

        dispatcher.Complete(exception: null);
        await enumerator.DisposeAsync();

        foreach (var recycledSegment in recycledSegments)
            EnsureSegmentStateWasCleared(recycledSegment, "a recycled free segment");
        Ensure(!dispatcher.HasRetainedReferencesForTests,
            "pooling with multiple recycled free segments must not retain stale items");

        var reused = PooledAsyncStreamDispatcher<ReferenceItem>.Rent(
            default,
            new ReferenceItemCodec());
        Ensure(ReferenceEquals(dispatcher, reused),
            "the test must rent the dispatcher that owns the cleared recycled segments");
        var reusedEnumerator = reused.GetAsyncEnumerator();
        for (var index = 0; index < ReusedLeaseItemCount; index++)
            await reused.DispatchAsync(Payload);

        var activeSegment = GetPrivateField(reused, "_consumerSegment");
        var firstReusedFreeSegment = GetPrivateField(activeSegment, "Next");
        var secondReusedFreeSegment = GetPrivateField(firstReusedFreeSegment, "Next");
        Ensure(ContainsReference(recycledSegments, firstReusedFreeSegment),
            "the next lease must reuse a cleared free segment after its active segment fills");
        Ensure(ContainsReference(recycledSegments, secondReusedFreeSegment),
            "the next lease must reuse the second cleared free segment after the first one fills");
        Ensure(!ReferenceEquals(firstReusedFreeSegment, secondReusedFreeSegment),
            "the next lease must traverse two distinct recycled free segments");

        reused.Complete(exception: null);
        var received = 0;
        while (await reusedEnumerator.MoveNextAsync())
            received++;
        await reusedEnumerator.DisposeAsync();

        Ensure(received == ReusedLeaseItemCount,
            "the next lease must safely read across both recycled free segments");
        PooledAsyncStreamDispatcher<ReferenceItem>.ClearPoolForTests();
    }
}
