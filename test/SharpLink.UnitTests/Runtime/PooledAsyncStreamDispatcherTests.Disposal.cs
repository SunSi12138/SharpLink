namespace SharpLink.UnitTests.Runtime;

public partial class PooledAsyncStreamDispatcherTests
{
    [Test]
    public async Task CompletedEnumeratorShouldNotReturnBeforeCallerDisposesIt()
    {
        PooledAsyncStreamDispatcher<ReferenceItem>.ClearPoolForTests();
        var dispatcher = PooledAsyncStreamDispatcher<ReferenceItem>.Rent(
            default,
            new ReferenceItemCodec());
        var enumerator = dispatcher.GetAsyncEnumerator();
        dispatcher.Complete(exception: null);

        Ensure(!await enumerator.MoveNextAsync(), "completed stream should end enumeration");
        Ensure(PooledAsyncStreamDispatcher<ReferenceItem>.RetainedCountForTests == 0,
            "MoveNext(false) must not pool an enumerator that await foreach still has to dispose");

        await enumerator.DisposeAsync();
        Ensure(PooledAsyncStreamDispatcher<ReferenceItem>.RetainedCountForTests == 1,
            "explicit enumerator disposal should return the completed dispatcher");
        await enumerator.DisposeAsync();
        Ensure(PooledAsyncStreamDispatcher<ReferenceItem>.RetainedCountForTests == 1,
            "repeated disposal must not return a dispatcher twice");
        Ensure(!dispatcher.HasRetainedReferencesForTests,
            "an idempotent disposal after pool return must not retain a completion holder on the common path");

        var reused = PooledAsyncStreamDispatcher<ReferenceItem>.Rent(
            default,
            new ReferenceItemCodec());
        Ensure(ReferenceEquals(dispatcher, reused),
            "a repeated disposal must not install stale completion state on the returned dispatcher");
        reused.Complete(exception: null);
        await reused.DisposeAsync();
        Ensure(PooledAsyncStreamDispatcher<ReferenceItem>.RetainedCountForTests == 1,
            "the next lease must still complete and return after an idempotent old disposal");
        PooledAsyncStreamDispatcher<ReferenceItem>.ClearPoolForTests();
    }

    [Test]
    public void SynchronousNoWaiterDisposeShouldNotAllocateCompletionState()
    {
        PooledAsyncStreamDispatcher<ReferenceItem>.ClearPoolForTests();
        var codec = new ReferenceItemCodec();

        // Warm the exact terminal/disposal path before measuring it. The state intentionally
        // remains attached during the measurement so ConcurrentStack pool-node allocation is
        // excluded; this measures only the first no-waiter DisposeAsync coordination.
        CompleteAndDisposeWhileAttached(codec);

        var dispatcher = PooledAsyncStreamDispatcher<ReferenceItem>.Rent(default, codec);
        var lease = (IStreamDispatchLease)dispatcher;
        var dispatchState = new AttachedDispatchState();
        lease.BindDispatchState(dispatchState);
        dispatcher.Complete(exception: null);

        var before = GC.GetAllocatedBytesForCurrentThread();
        dispatcher.DisposeAsync().GetAwaiter().GetResult();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Ensure(allocated == 0,
            $"a synchronous no-waiter disposal allocated {allocated} bytes for completion coordination");
        Ensure(dispatchState.CloseCount == 2,
            "remote completion and consumer disposal must each close the attached dispatch state");
        Ensure(PooledAsyncStreamDispatcher<ReferenceItem>.RetainedCountForTests == 0,
            "the attached terminal state must prevent pool return until it is detached");

        dispatchState.Detach();
        lease.OnDispatchesDrained();
        Ensure(PooledAsyncStreamDispatcher<ReferenceItem>.RetainedCountForTests == 1,
            "the finalized no-waiter dispatcher must return once detach completes");
        Ensure(!dispatcher.HasRetainedReferencesForTests,
            "pool return after a no-waiter disposal must not retain a completion holder");
        PooledAsyncStreamDispatcher<ReferenceItem>.ClearPoolForTests();
    }

    [Test]
    public async Task DelayedOldPoolReturnShouldNotReturnOrClearReusedLease()
    {
        PooledAsyncStreamDispatcher<ReferenceItem>.ClearPoolForTests();
        using var dispatchState = new CoordinatedPoolReturnState(RaceCoordinationTimeout);
        var dispatcher = PooledAsyncStreamDispatcher<ReferenceItem>.Rent(default, new ReferenceItemCodec());
        var current = dispatcher;
        var oldLease = (IStreamDispatchLease)dispatcher;
        Task? firstReturn = null;
        Task? secondReturn = null;
        try
        {
            oldLease.BindDispatchState(dispatchState);
            dispatcher.Complete(exception: null);
            await dispatcher.DisposeAsync();
            Ensure(PooledAsyncStreamDispatcher<ReferenceItem>.RetainedCountForTests == 0,
                "the attached old lease must remain outside the pool before the coordinated returns");

            dispatchState.CoordinateReturns();
            firstReturn = LongRunningTestWorker.Run(() => oldLease.OnDispatchesDrained());
            secondReturn = LongRunningTestWorker.Run(() => oldLease.OnDispatchesDrained());
            Ensure(dispatchState.WaitForBothPrechecks(RaceCoordinationTimeout),
                "both old-lease return contenders must reach the final eligibility precheck");

            var winner = await Task.WhenAny(firstReturn, secondReturn).WaitAsync(RaceCoordinationTimeout);
            await winner;
            var delayedReturn = ReferenceEquals(winner, firstReturn) ? secondReturn : firstReturn;
            Ensure(!delayedReturn.IsCompleted,
                "one old-lease contender must remain delayed while the other returns the dispatcher");
            var retained = PooledAsyncStreamDispatcher<ReferenceItem>.RetainedCountForTests;
            Ensure(retained == 1,
                $"the winning old-lease contender must return the dispatcher exactly once (retained={retained})");

            var reused = PooledAsyncStreamDispatcher<ReferenceItem>.Rent(default, new ReferenceItemCodec(new object()));
            current = reused;
            Ensure(ReferenceEquals(dispatcher, reused),
                "the test must rent the exact dispatcher instance returned by the winning contender");

            dispatchState.ReleaseDelayedReturn();
            await Task.WhenAll(firstReturn, secondReturn).WaitAsync(RaceCoordinationTimeout);
            retained = PooledAsyncStreamDispatcher<ReferenceItem>.RetainedCountForTests;
            var referencesIntact = reused.HasRetainedReferencesForTests;
            Ensure(retained == 0 && referencesIntact,
                $"a delayed old return must neither pool nor clear the reused lease " +
                $"(retained={retained}, referencesIntact={referencesIntact})");
        }
        finally
        {
            dispatchState.ReleaseAllForCleanup();
            if (firstReturn is not null)
                await LongRunningTestWorker.JoinAsync(firstReturn, RaceCoordinationTimeout);
            if (secondReturn is not null)
                await LongRunningTestWorker.JoinAsync(secondReturn, RaceCoordinationTimeout);
            current.Complete(exception: null);
            await current.DisposeAsync();
            PooledAsyncStreamDispatcher<ReferenceItem>.ClearPoolForTests();
        }
    }

    [Test]
    public async Task EarlyDisposeShouldNotPoolWhileProducerIsDecoding()
    {
        PooledAsyncStreamDispatcher<ReferenceItem>.ClearPoolForTests();
        using var entered = new ManualResetEventSlim();
        using var producerStarted = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var blockingCodec = new ReferenceItemCodec(
            marker: null,
            beforeDeserialize: () =>
            {
                entered.Set();
                release.Wait(TimeSpan.FromSeconds(5));
            });
        var first = PooledAsyncStreamDispatcher<ReferenceItem>.Rent(default, blockingCodec);
        var manager = new StreamManager();
        manager.Register(77, 0, first);
        first.SetConsumerAbandonedCallback(_ => manager.Unregister(77, 0), 77);

        Task? producer = null;
        Task? disposing = null;
        PooledAsyncStreamDispatcher<ReferenceItem>? second = null;
        try
        {
            // The blocking decoder needs a test-owned worker, not the shared pool whose
            // scheduling delay would otherwise consume the decode-entry assertion budget.
            producer = Task.Factory.StartNew(() =>
            {
                producerStarted.Set();
                manager.DispatchChunkAsync(77, 0, Payload).GetAwaiter().GetResult();
            }, CancellationToken.None,
                TaskCreationOptions.DenyChildAttach | TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
            Ensure(producerStarted.Wait(TimeSpan.FromSeconds(3)), "the owned producer must start");
            var enteredDecode = entered.Wait(TimeSpan.FromSeconds(3));
            if (!enteredDecode && producer.IsCompleted)
                await producer;
            Ensure(enteredDecode, "producer must enter decode");
            disposing = first.DisposeAsync().AsTask();
            Ensure(!disposing.IsCompleted, "early disposal must wait for an acquired decode");

            release.Set();
            await disposing.WaitAsync(TimeSpan.FromSeconds(3));

            second = PooledAsyncStreamDispatcher<ReferenceItem>.Rent(
                default,
                new ReferenceItemCodec());
            await producer.WaitAsync(TimeSpan.FromSeconds(3));
            second.Complete(exception: null);
            await second.DisposeAsync();
            second = null;
            Ensure(PooledAsyncStreamDispatcher<ReferenceItem>.RetainedCountForTests == 1,
                "the safely reused dispatcher should return exactly once");
        }
        finally
        {
            release.Set();
            if (producer is not null)
                await LongRunningTestWorker.JoinAsync(producer, TimeSpan.FromSeconds(3));
            manager.Unregister(77, 0);
            if (disposing is not null)
                await LongRunningTestWorker.JoinAsync(disposing, TimeSpan.FromSeconds(3));
            else
            {
                first.Complete(exception: null);
                await first.DisposeAsync();
            }
            if (second is not null)
            {
                second.Complete(exception: null);
                await second.DisposeAsync();
            }
            PooledAsyncStreamDispatcher<ReferenceItem>.ClearPoolForTests();
        }
    }

    [Test]
    public async Task ConsumerDisposeShouldAwaitDispatchDrainBeforeFinalCreditAndAbandonmentCallback()
    {
        PooledAsyncStreamDispatcher<ReferenceItem>.ClearPoolForTests();
        using var dispatchEntered = new ManualResetEventSlim();
        using var releaseDispatch = new ManualResetEventSlim();
        var events = new List<string>();
        var finalCredit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var abandonmentCallback = new TaskCompletionSource<IStreamDispatchState>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var abandonmentCallbackCount = 0;
        var manager = new StreamManager(
            new RuntimeConcurrencyOptions(),
            null,
            (_, _, _) =>
            {
                events.Add("final-credit");
                finalCredit.TrySetResult();
            },
            null);
        var dispatcher = PooledAsyncStreamDispatcher<ReferenceItem>.Rent(
            default,
            new ReferenceItemCodec(
                marker: null,
                beforeDeserialize: () =>
                {
                    events.Add("dispatch-entered");
                    dispatchEntered.Set();
                    releaseDispatch.Wait(RaceCoordinationTimeout);
                }));
        const long requestId = 93;
        manager.Register(requestId, 0, dispatcher);
        dispatcher.SetConsumerAbandonedCallback(
            (abandonedRequestId, dispatchState) =>
            {
                var drainedDispatchState = dispatchState ?? throw new Exception(
                    "the registered dispatcher must expose its dispatch state to abandonment cleanup");
                Ensure(!drainedDispatchState.HasActiveDispatches,
                    "the abandonment callback must observe the acquired dispatch as drained");
                Interlocked.Increment(ref abandonmentCallbackCount);
                events.Add("consumer-abandoned");
                abandonmentCallback.TrySetResult(drainedDispatchState);
                manager.Unregister(abandonedRequestId, 0);
                return ValueTask.CompletedTask;
            },
            requestId);

        var producer = Task.Run(async () => await manager.DispatchChunkAsync(requestId, 0, Payload));
        Ensure(dispatchEntered.Wait(RaceCoordinationTimeout),
            "the producer must hold the stream-manager dispatch lease before disposal starts");
        var disposing = dispatcher.DisposeAsync().AsTask();
        var concurrentDispose = dispatcher.DisposeAsync().AsTask();
        Ensure(!disposing.IsCompleted && !concurrentDispose.IsCompleted &&
               !finalCredit.Task.IsCompleted && !abandonmentCallback.Task.IsCompleted,
            "consumer disposal callers must await the dispatch-drained signal before final credit or abandonment callback");
        Ensure(PooledAsyncStreamDispatcher<ReferenceItem>.RetainedCountForTests == 0,
            "the dispatcher must not return to the pool while its acquired dispatch is still active");

        releaseDispatch.Set();
        await Task.WhenAll(
            producer,
            finalCredit.Task,
            abandonmentCallback.Task,
            disposing,
            concurrentDispose).WaitAsync(RaceCoordinationTimeout);

        Ensure(events.Count == 3 &&
               events[0] == "dispatch-entered" &&
               events[1] == "final-credit" &&
               events[2] == "consumer-abandoned",
            "the acquired dispatch must publish final credit before consumer-abandoned cleanup");
        Ensure(Volatile.Read(ref abandonmentCallbackCount) == 1,
            "consumer abandonment must invoke its terminal callback exactly once across concurrent disposal callers");
        Ensure(PooledAsyncStreamDispatcher<ReferenceItem>.RetainedCountForTests == 1,
            "the dispatcher must finalize and return only after the drain and abandonment callback complete");
        PooledAsyncStreamDispatcher<ReferenceItem>.ClearPoolForTests();
    }

    [Test]
    public async Task RemoteCompletionBeforeConsumerDisposeShouldSkipAbandonmentAndCompleteSynchronously()
    {
        PooledAsyncStreamDispatcher<ReferenceItem>.ClearPoolForTests();
        var dispatcher = PooledAsyncStreamDispatcher<ReferenceItem>.Rent(
            default,
            new ReferenceItemCodec());
        var abandonmentCallbacks = 0;
        dispatcher.SetConsumerAbandonedCallback(
            _ => Interlocked.Increment(ref abandonmentCallbacks),
            requestId: 94);

        dispatcher.Complete(exception: null);
        var disposing = dispatcher.DisposeAsync();
        Ensure(disposing.IsCompletedSuccessfully,
            "the normal no-waiter remote-completion path must not suspend consumer disposal");
        await disposing;

        Ensure(Volatile.Read(ref abandonmentCallbacks) == 0,
            "a remote terminal completion must not be reported as consumer abandonment");
        Ensure(PooledAsyncStreamDispatcher<ReferenceItem>.RetainedCountForTests == 1,
            "the normal remote-completion path must retain the completed dispatcher once");
        PooledAsyncStreamDispatcher<ReferenceItem>.ClearPoolForTests();
    }

    [Test]
    public async Task RemoteCompletionMustHoldConsumerDisposeUntilTerminalPublicationFinishes()
    {
        PooledAsyncStreamDispatcher<ReferenceItem>.ClearPoolForTests();
        var dispatcher = PooledAsyncStreamDispatcher<ReferenceItem>.Rent(
            default,
            new ReferenceItemCodec());
        var state = new GatedCloseDispatchState();
        ((IStreamDispatchLease)dispatcher).BindDispatchState(state);
        var abandonmentCallbacks = 0;
        dispatcher.SetConsumerAbandonedCallback(
            _ => Interlocked.Increment(ref abandonmentCallbacks),
            requestId: 95);

        var remoteComplete = Task.Run(() => dispatcher.Complete(exception: null));
        await state.FirstCloseEntered.WaitAsync(RaceCoordinationTimeout);
        var consumerStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var disposing = Task.Run(async () =>
        {
            consumerStarted.TrySetResult();
            await dispatcher.DisposeAsync();
        });
        try
        {
            await consumerStarted.Task.WaitAsync(RaceCoordinationTimeout);
            Ensure(!disposing.IsCompleted,
                "consumer disposal must not bypass a remote terminal publication that is still closing its dispatch state");
            Ensure(!state.WasClosedConcurrently,
                "consumer disposal must not race a remote terminal close before that terminal publication finishes");
            Ensure(state.CloseCount == 1,
                "the remote terminal must own exactly the first dispatch-state close before consumer disposal resumes");

            state.ReleaseFirstClose();
            await Task.WhenAll(remoteComplete, disposing).WaitAsync(RaceCoordinationTimeout);

            Ensure(Volatile.Read(ref abandonmentCallbacks) == 0,
                "a remote terminal winner must not report consumer abandonment while disposal joins it");
            Ensure(state.CloseCount == 2 && !state.WasClosedConcurrently,
                "the consumer must perform its second dispatch-state close only after remote publication finishes");
            Ensure(PooledAsyncStreamDispatcher<ReferenceItem>.RetainedCountForTests == 1,
                "pool return must wait for the remote terminal publication and consumer disposal to finish");
        }
        finally
        {
            state.ReleaseFirstClose();
            await Task.WhenAll(remoteComplete, disposing).WaitAsync(RaceCoordinationTimeout);
            PooledAsyncStreamDispatcher<ReferenceItem>.ClearPoolForTests();
        }
    }

    [Test]
    public async Task LateDispatchStateBindingAfterTerminalCompletionMustCloseTheState()
    {
        PooledAsyncStreamDispatcher<ReferenceItem>.ClearPoolForTests();
        var dispatcher = PooledAsyncStreamDispatcher<ReferenceItem>.Rent(
            default,
            new ReferenceItemCodec());
        var state = new GatedCloseDispatchState(blockFirstClose: false);

        dispatcher.Complete(exception: null);
        ((IStreamDispatchLease)dispatcher).BindDispatchState(state);
        Ensure(state.IsClosed,
            "a dispatch state bound after terminal completion must be closed before it can accept another frame");

        await dispatcher.DisposeAsync();
        Ensure(PooledAsyncStreamDispatcher<ReferenceItem>.RetainedCountForTests == 1,
            "the late-bound closed state must still allow the completed dispatcher to return once");
        PooledAsyncStreamDispatcher<ReferenceItem>.ClearPoolForTests();
    }

    [Test]
    public async Task AttachedDispatcherShouldNotReturnToPoolWhenPendingCompletionOwnsTheSlot()
    {
        PooledAsyncStreamDispatcher<ReferenceItem>.ClearPoolForTests();
        var manager = new StreamManager();
        var first = PooledAsyncStreamDispatcher<ReferenceItem>.Rent(default, new ReferenceItemCodec());
        manager.Register(91, 0, first);
        first.SetConsumerAbandonedCallback(_ => { }, 91);

        await first.DisposeAsync();
        Ensure(PooledAsyncStreamDispatcher<ReferenceItem>.RetainedCountForTests == 0,
            "a closed but still attached dispatcher must not enter the process-wide pool");

        var second = PooledAsyncStreamDispatcher<ReferenceItem>.Rent(default, new ReferenceItemCodec());
        Ensure(!ReferenceEquals(first, second),
            "a delayed pending completion must not share its dispatcher with a new lease");

        manager.Unregister(91, 0);
        Ensure(PooledAsyncStreamDispatcher<ReferenceItem>.RetainedCountForTests == 1,
            "detaching the old entry should make its disposed dispatcher reusable");
        second.Complete(exception: null);
        await second.DisposeAsync();
        PooledAsyncStreamDispatcher<ReferenceItem>.ClearPoolForTests();
    }

    [Test]
    public async Task AsyncConsumerAbandonmentShouldJoinTerminalCleanupBeforeDisposeReturns()
    {
        PooledAsyncStreamDispatcher<ReferenceItem>.ClearPoolForTests();
        var manager = new StreamManager();
        var dispatcher = PooledAsyncStreamDispatcher<ReferenceItem>.Rent(
            default,
            new ReferenceItemCodec());
        manager.Register(92, 0, dispatcher);
        var callbackEntered = new TaskCompletionSource<IStreamDispatchState>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCallback = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        dispatcher.SetConsumerAbandonedCallback(
            async (requestId, dispatchState) =>
            {
                callbackEntered.TrySetResult(dispatchState ?? throw new Exception(
                    "registered dispatcher must expose its dispatch state"));
                await releaseCallback.Task.ConfigureAwait(false);
                manager.Unregister(requestId, 0);
            },
            92);

        var disposing = dispatcher.DisposeAsync().AsTask();
        var state = await callbackEntered.Task.WaitAsync(RaceCoordinationTimeout);
        var deferredContinuations = new QueuedSynchronizationContext();
        var originalContext = SynchronizationContext.Current;
        Task concurrentDispose;
        try
        {
            SynchronizationContext.SetSynchronizationContext(deferredContinuations);
            concurrentDispose = dispatcher.DisposeAsync().AsTask();
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(originalContext);
        }

        Ensure(!disposing.IsCompleted && !concurrentDispose.IsCompleted && !state.IsDetached,
            "disposal must join asynchronous terminal cleanup before finalizing its lease");
        Ensure(PooledAsyncStreamDispatcher<ReferenceItem>.RetainedCountForTests == 0,
            "an asynchronously cleaning dispatcher must not enter the pool");

        releaseCallback.TrySetResult();
        await disposing.WaitAsync(RaceCoordinationTimeout);
        var reused = PooledAsyncStreamDispatcher<ReferenceItem>.Rent(
            default,
            new ReferenceItemCodec());
        Ensure(ReferenceEquals(dispatcher, reused),
            "the first disposal must return the exact old lease before the concurrent caller resumes");
        await concurrentDispose.WaitAsync(RaceCoordinationTimeout);
        Ensure(deferredContinuations.PostCount == 0,
            "a concurrent disposal must await its generation-scoped completion instead of polling through a queued continuation");
        Ensure(state.IsDetached,
            "the terminal callback must detach the completed stream before disposal returns");
        reused.Complete(exception: null);
        await reused.DisposeAsync();
        Ensure(PooledAsyncStreamDispatcher<ReferenceItem>.RetainedCountForTests == 1,
            "the dispatcher should become reusable only after terminal cleanup completes");
        Ensure(!dispatcher.HasRetainedReferencesForTests,
            "the old generation's concurrent-dispose completion must not remain on the reused pooled dispatcher");
        PooledAsyncStreamDispatcher<ReferenceItem>.ClearPoolForTests();
    }

    [Test]
    public async Task StaleConcurrentDisposeCompletionMustNotPoisonTheNextLease()
    {
        PooledAsyncStreamDispatcher<ReferenceItem>.ClearPoolForTests();
        var firstCleanupEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstCleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var oldWaiterAtInstall = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseOldWaiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var nextCleanupEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseNextCleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = PooledAsyncStreamDispatcher<ReferenceItem>.Rent(default, new ReferenceItemCodec());
        first.SetConsumerAbandonedCallback(
            async (_, _) =>
            {
                firstCleanupEntered.TrySetResult();
                await releaseFirstCleanup.Task.ConfigureAwait(false);
            },
            requestId: 97);

        Task? firstDispose = null;
        Task? oldConcurrentDispose = null;
        Task? nextDispose = null;
        Task? nextConcurrentDispose = null;
        try
        {
            firstDispose = first.DisposeAsync().AsTask();
            await firstCleanupEntered.Task.WaitAsync(RaceCoordinationTimeout);
            first.SetBeforeConcurrentDisposeCompletionInstallForTests(() =>
            {
                oldWaiterAtInstall.TrySetResult();
                releaseOldWaiter.Task.GetAwaiter().GetResult();
            });

            oldConcurrentDispose = Task.Run(async () => await first.DisposeAsync());
            await oldWaiterAtInstall.Task.WaitAsync(RaceCoordinationTimeout);

            releaseFirstCleanup.TrySetResult();
            await firstDispose.WaitAsync(RaceCoordinationTimeout);
            var next = PooledAsyncStreamDispatcher<ReferenceItem>.Rent(default, new ReferenceItemCodec());
            Ensure(ReferenceEquals(first, next),
                "the first lease must return before the deliberately delayed old waiter resumes");

            releaseOldWaiter.TrySetResult();
            await oldConcurrentDispose.WaitAsync(RaceCoordinationTimeout);

            next.SetConsumerAbandonedCallback(
                async (_, _) =>
                {
                    nextCleanupEntered.TrySetResult();
                    await releaseNextCleanup.Task.ConfigureAwait(false);
                },
                requestId: 98);
            nextDispose = next.DisposeAsync().AsTask();
            await nextCleanupEntered.Task.WaitAsync(RaceCoordinationTimeout);
            nextConcurrentDispose = next.DisposeAsync().AsTask();

            Ensure(!nextConcurrentDispose.IsCompleted,
                "a stale old-generation completion must be removed so the next lease's concurrent disposer waits for its own cleanup");

            releaseNextCleanup.TrySetResult();
            await Task.WhenAll(nextDispose, nextConcurrentDispose).WaitAsync(RaceCoordinationTimeout);
            Ensure(PooledAsyncStreamDispatcher<ReferenceItem>.RetainedCountForTests == 1 &&
                   !next.HasRetainedReferencesForTests,
                "the recovered next lease must return once without retaining either generation's completion holder");
        }
        finally
        {
            releaseOldWaiter.TrySetResult();
            releaseFirstCleanup.TrySetResult();
            releaseNextCleanup.TrySetResult();
            if (firstDispose is not null)
                await CaptureFailureAsync(firstDispose);
            if (oldConcurrentDispose is not null)
                await CaptureFailureAsync(oldConcurrentDispose);
            if (nextDispose is not null)
                await CaptureFailureAsync(nextDispose);
            if (nextConcurrentDispose is not null)
                await CaptureFailureAsync(nextConcurrentDispose);
            PooledAsyncStreamDispatcher<ReferenceItem>.ClearPoolForTests();
        }
    }

    [Test]
    public async Task CompleteRacingDisposeAwaitingRemoteTerminalPublicationMustAlwaysFinishDispose()
    {
        // Regression for issue #206: the remote-terminal publication double-check used plain
        // Volatile.Reads on both sides, which lost the completion signal under x86
        // store-buffer reordering and left DisposeAsync hanging forever (the hang then
        // stranded the NotInParallel "dispatcher-pool" key and stalled the whole test engine).
        // This test deterministically parks Complete between the publication state write's
        // predecessor and successor so DisposeAsync must install its completion while the
        // publication is still in flight, then verifies the publisher-side fenced re-read
        // observes the installed completion.
        PooledAsyncStreamDispatcher<ReferenceItem>.ClearPoolForTests();
        var codec = new ReferenceItemCodec();
        var dispatcher = PooledAsyncStreamDispatcher<ReferenceItem>.Rent(default, codec);
        var publishGateReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePublish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completionInstalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? disposeTask = null;
        try
        {
            dispatcher.SetBeforeRemoteTerminalPublicationPublishForTests(() =>
            {
                publishGateReached.TrySetResult();
                releasePublish.Task.GetAwaiter().GetResult();
            });
            dispatcher.SetAfterRemoteTerminalPublicationCompletionInstallForTests(() =>
                completionInstalled.TrySetResult());

            var completeTask = Task.Run(() => dispatcher.Complete(exception: null));
            await publishGateReached.Task.WaitAsync(RaceCoordinationTimeout);

            disposeTask = dispatcher.DisposeAsync().AsTask();
            await completionInstalled.Task.WaitAsync(RaceCoordinationTimeout);

            Ensure(!disposeTask.IsCompleted,
                "the dispose must stay pending until the remote terminal publication is released");

            releasePublish.TrySetResult();
            await completeTask.WaitAsync(RaceCoordinationTimeout);
            await disposeTask.WaitAsync(RaceCoordinationTimeout);

            Ensure(!dispatcher.HasRetainedReferencesForTests,
                "the completed dispose must clear the remote-terminal publication holder before pooling");
        }
        finally
        {
            releasePublish.TrySetResult();
            if (disposeTask is not null)
                await CaptureFailureAsync(disposeTask);
            PooledAsyncStreamDispatcher<ReferenceItem>.ClearPoolForTests();
        }
    }

    [Test]
    public async Task CompleteFinishingBeforeDisposeInstallsItsCompletionMustStillReleaseTheDispose()
    {
        // Regression for issue #206, second half of the double-check: the publisher's fenced
        // re-read observed a null completion and the waiter installed afterwards — the waiter's
        // own fenced re-check must then observe the already-published state and complete itself.
        // This test parks the waiter before it installs its completion, lets Complete finish
        // entirely (its re-read must find nothing), and then releases the waiter.
        PooledAsyncStreamDispatcher<ReferenceItem>.ClearPoolForTests();
        var codec = new ReferenceItemCodec();
        var dispatcher = PooledAsyncStreamDispatcher<ReferenceItem>.Rent(default, codec);
        var publishGateReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePublish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var installGateReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseInstall = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? disposeTask = null;
        try
        {
            dispatcher.SetBeforeRemoteTerminalPublicationPublishForTests(() =>
            {
                publishGateReached.TrySetResult();
                releasePublish.Task.GetAwaiter().GetResult();
            });
            dispatcher.SetBeforeRemoteTerminalPublicationCompletionInstallForTests(() =>
            {
                installGateReached.TrySetResult();
                releaseInstall.Task.GetAwaiter().GetResult();
            });

            var completeTask = Task.Run(() => dispatcher.Complete(exception: null));
            await publishGateReached.Task.WaitAsync(RaceCoordinationTimeout);

            // The install gate blocks synchronously inside DisposeAsync's sync prefix, so the
            // dispose must run on its own thread or the test thread would park itself.
            disposeTask = Task.Run(async () => await dispatcher.DisposeAsync());
            await installGateReached.Task.WaitAsync(RaceCoordinationTimeout);

            Ensure(!disposeTask.IsCompleted,
                "the dispose must stay pending while its completion install is parked");

            releasePublish.TrySetResult();
            await completeTask.WaitAsync(RaceCoordinationTimeout);

            Ensure(!disposeTask.IsCompleted,
                "the parked dispose must not complete before its own re-check runs");

            releaseInstall.TrySetResult();
            await disposeTask.WaitAsync(RaceCoordinationTimeout);

            Ensure(!dispatcher.HasRetainedReferencesForTests,
                "the completed dispose must clear the remote-terminal publication holder before pooling");
        }
        finally
        {
            releasePublish.TrySetResult();
            releaseInstall.TrySetResult();
            if (disposeTask is not null)
                await CaptureFailureAsync(disposeTask);
            PooledAsyncStreamDispatcher<ReferenceItem>.ClearPoolForTests();
        }
    }
}
