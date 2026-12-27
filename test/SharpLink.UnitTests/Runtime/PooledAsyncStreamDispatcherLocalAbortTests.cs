using System.Buffers;

namespace SharpLink.UnitTests.Runtime;

[NotInParallel("dispatcher-pool")]
public class PooledAsyncStreamDispatcherLocalAbortTests
{
    [Test]
    public async Task FinalRegistrationReleaseBeforeDisposeNotificationMustWakeTheCancellationOwner()
    {
        var dispatcher = PooledAsyncStreamDispatcher<int>.Rent(default, Int32Codec.Instance);
        var abort = (IStreamLocalAbortDispatcher)dispatcher;
        var generation = dispatcher.CapturePhysicalLeaseGeneration();
        var registration = dispatcher.RetainForRegistration();
        Task? joined = null;
        var joinedWhileDisposing = false;
        var returned = false;
        var returnedBeforeNotification = false;
        dispatcher.SetConsumerAbandonedCallback(_ =>
        {
            joined = abort.JoinDisposalAsync(generation).AsTask();
            joinedWhileDisposing = !joined.IsCompleted;
        }, requestId: 77);
        dispatcher.SetAfterReturnTransitionForTests(() => returned = true);
        dispatcher.SetAfterDisposeFinalizedForTests(() =>
        {
            // The last producer may release between publication of the finalized
            // lease and the disposing thread's lookup of its lazy completion.
            dispatcher.ReleaseRegistrationRetention(registration);
            returnedBeforeNotification = returned;
        });

        await dispatcher.DisposeAsync();
        Ensure(joinedWhileDisposing && returnedBeforeNotification,
            "the last producer must return the rental while the cancellation owner is waiting");
        Ensure(joined is { IsCompletedSuccessfully: true },
            "returning a finalized rental cannot discard the cancellation owner's disposal signal");
    }

    [Test]
    public async Task FailedDisposalCreditMustAlsoReachTheJoiningAbortBeforeReuse()
    {
        PooledAsyncStreamDispatcher<CreditItem>.ClearPoolForTests();
        var codec = new CreditItemCodec();
        var dispatcher = PooledAsyncStreamDispatcher<CreditItem>.Rent(default, codec);
        var generation = dispatcher.CapturePhysicalLeaseGeneration();
        var abort = (IStreamLocalAbortDispatcher)dispatcher;
        var failure = new InvalidOperationException("credit callback failed");
        Task? retirement = null;
        var joined = false;
        var credited = 0;
        var returns = 0;
        dispatcher.SetAfterReturnTransitionForTests(() => Interlocked.Increment(ref returns));
        dispatcher.SetBytesConsumedCallback((_, _, bytes) =>
        {
            credited += bytes;
            // The disposing reader still owns the credit callback. Reenter the
            // cancellation owner before the callback has reported its failure.
            retirement = abort.RetireLocalAbortBufferAsync(generation).AsTask();
            joined = !retirement.IsCompleted;
            throw failure;
        }, requestId: 78, streamId: 0);
        var reader = dispatcher.GetAsyncEnumerator();
        await dispatcher.DispatchAsync(Encode(42));
        Ensure(abort.TryCompleteLocalAbort(generation, new OperationCanceledException()) ==
            StreamLocalAbortResult.Claimed, "the local stop must own this response");

        async Task DisposeReaderAsync() => await reader.DisposeAsync();
        var disposalFailure = await CaptureFailureAsync(DisposeReaderAsync());
        Ensure(joined && retirement is not null, "the cancellation must join the active delivery of credit");
        var retirementFailure = await CaptureFailureAsync(retirement!.WaitAsync(TimeSpan.FromSeconds(5)));
        Ensure(ReferenceEquals(disposalFailure, failure) && ReferenceEquals(retirementFailure, failure),
            "disposal and retirement must observe the same callback failure");
        Ensure(credited == sizeof(int) && Volatile.Read(ref returns) == 1,
            "the failed callback must not repeat credit or prevent the dispatcher from returning");
        Ensure(!dispatcher.HasRetainedReferencesForTests, "the pool must not retain the failed callback or its waiter");

        var next = PooledAsyncStreamDispatcher<CreditItem>.Rent(default, codec);
        try
        {
            Ensure(ReferenceEquals(next, dispatcher), "the next call must exercise the same dispatcher");
            await next.DispatchAsync(Encode(7));
            next.Complete(exception: null);
            var current = next.GetAsyncEnumerator();
            Ensure(await current.MoveNextAsync() && current.Current.Value == 7 && !await current.MoveNextAsync(),
                "the next rental must observe only its own response");
        }
        finally
        {
            await next.DisposeAsync();
            PooledAsyncStreamDispatcher<CreditItem>.ClearPoolForTests();
        }
    }

    // Use a reference payload so the pool check can detect stale Current and buffer entries.
    private sealed record CreditItem(int Value);

    private sealed class CreditItemCodec : IRpcCodec<CreditItem>
    {
        public void Serialize(in CreditItem value, IBufferWriter<byte> buffer) => throw new NotSupportedException();
        public CreditItem Deserialize(in ReadOnlySequence<byte> buffer) => new(Int32Codec.Instance.Deserialize(buffer));
    }

    [Test]
    public async Task LocalAbortShouldPreemptBufferedDeliveryAndReturnCredit()
    {
        PooledAsyncStreamDispatcher<int>.ClearPoolForTests();
        var dispatcher = PooledAsyncStreamDispatcher<int>.Rent(default, Int32Codec.Instance);
        var creditedBytes = 0;
        dispatcher.SetBytesConsumedCallback(
            (_, _, bytes) => Interlocked.Add(ref creditedBytes, bytes),
            requestId: 71,
            streamId: 0);
        var enumerator = dispatcher.GetAsyncEnumerator();

        await dispatcher.DispatchAsync(Encode(1));
        await dispatcher.DispatchAsync(Encode(2));
        await dispatcher.DispatchAsync(Encode(3));

        var terminal = new SharpLinkException(
            SharpLinkErrorCode.DeadlineExceeded,
            "test deadline");
        var localAbort = (IStreamLocalAbortDispatcher)dispatcher;
        localAbort.CompleteLocalAbort(terminal);

        var failure = await CaptureFailureAsync(enumerator.MoveNextAsync().AsTask());
        Ensure(failure is SharpLinkException { Code: SharpLinkErrorCode.DeadlineExceeded },
            "a local deadline terminal must win before any buffered response item is delivered");
        Ensure(Volatile.Read(ref creditedBytes) == 0,
            "buffered receive credit must remain owned until local-abort retirement");

        localAbort.RetireLocalAbortBuffer();
        Ensure(Volatile.Read(ref creditedBytes) == 12,
            "retiring three discarded Int32 frames must return all buffered receive credit");

        await enumerator.DisposeAsync();
        PooledAsyncStreamDispatcher<int>.ClearPoolForTests();
    }

    [Test]
    public async Task DeadlineDuringDispatchShouldLeaveTheRouteToTheDrain()
    {
        const long requestId = 76;
        var dispatcher = PooledAsyncStreamDispatcher<int>.Rent(default, Int32Codec.Instance);
        await using var enumerator = dispatcher.GetAsyncEnumerator();
        var registration = dispatcher.RetainForRegistration();
        var localAbort = (IStreamLocalAbortDispatcher)dispatcher;
        var deadline = new SharpLinkException(SharpLinkErrorCode.DeadlineExceeded, "test deadline");
        var credited = 0;
        var terminals = 0;
        Task? drain = null;
        StreamManager? manager = null;
        manager = new StreamManager(
            new RuntimeConcurrencyOptions(),
            (id, stream, _) =>
            {
                // Acceptance runs inside the dispatch lease, before decoding.
                localAbort.CompleteLocalAbort(deadline);
                Ensure(!dispatcher.TryCloseAbortedRegistration(),
                    "registration must not unregister a route with an acquired dispatch");
                drain = manager!.CompleteStreamAfterDispatchesAsync(id, stream, deadline).AsTask();
                Ensure(!drain.IsCompleted && terminals == 0, "the dispatch still owns receive credit");
            },
            (_, _, bytes) => credited += bytes,
            (_, _) =>
            {
                Ensure(credited == sizeof(int), "the last dispatch must return credit before the terminal");
                terminals++;
            });
        try
        {
            manager.Register(requestId, 0, dispatcher);
            await manager.DispatchChunkAsync(requestId, 0, Encode(17));
            await (drain ?? throw new Exception("dispatch was not admitted")).WaitAsync(TimeSpan.FromSeconds(5));
            Ensure(manager.ActiveStreamCount == 0 && terminals == 1, "drain must retire the route");
        }
        finally
        {
            manager.Unregister(requestId, 0);
            localAbort.RetireLocalAbortBuffer();
            dispatcher.ReleaseRegistrationRetention(registration);
        }

        Ensure(manager.ActiveStreamCount == 0 && terminals == 1 && credited == sizeof(int),
            "a repeated unregister and buffer retirement must not duplicate the terminal or the credit");
        var failure = await CaptureFailureAsync(enumerator.MoveNextAsync().AsTask()).WaitAsync(TimeSpan.FromSeconds(5));
        Ensure(ReferenceEquals(failure, deadline), "the original deadline must preempt the acquired item");
    }

    [Test]
    public async Task ConsumerDeliveryGateShouldClaimDeadlineBeforeBufferedItemPublishes()
    {
        PooledAsyncStreamDispatcher<int>.ClearPoolForTests();
        var dispatcher = PooledAsyncStreamDispatcher<int>.Rent(default, Int32Codec.Instance);
        var creditedBytes = 0;
        dispatcher.SetBytesConsumedCallback(
            (_, _, bytes) => Interlocked.Add(ref creditedBytes, bytes),
            requestId: 74,
            streamId: 0);
        var localAbort = (IStreamLocalAbortDispatcher)dispatcher;
        var terminal = new SharpLinkException(
            SharpLinkErrorCode.DeadlineExceeded,
            "deadline claimed at delivery");
        var gate = new DeadlineDeliveryGate(localAbort, terminal);
        dispatcher.SetConsumerAbandonedCallback(gate.OnConsumerAbandonedAsync, requestId: 74);
        var enumerator = dispatcher.GetAsyncEnumerator();

        await dispatcher.DispatchAsync(Encode(17));

        var failure = await CaptureFailureAsync(enumerator.MoveNextAsync().AsTask());
        Ensure(gate.ClaimCount == 1,
            "the owning logical call must be consulted before the buffered dequeue claim");
        Ensure(failure is SharpLinkException { Code: SharpLinkErrorCode.DeadlineExceeded },
            "a delivery-time deadline win must preempt a previously buffered response item");
        Ensure(Volatile.Read(ref creditedBytes) == 0,
            "the preempted buffered item must not publish receive credit as delivered");

        localAbort.RetireLocalAbortBuffer();
        Ensure(Volatile.Read(ref creditedBytes) == 4,
            "retiring the preempted buffered item must return its receive credit exactly once");
        await enumerator.DisposeAsync();
        PooledAsyncStreamDispatcher<int>.ClearPoolForTests();
    }

    [Test]
    public async Task DeliveryGateMustNotPreemptBufferedItemsAfterRemoteTerminalWon()
    {
        PooledAsyncStreamDispatcher<int>.ClearPoolForTests();
        var dispatcher = PooledAsyncStreamDispatcher<int>.Rent(default, Int32Codec.Instance);
        var gate = new AlreadyTerminalDeliveryGate();
        dispatcher.SetConsumerAbandonedCallback(gate.OnConsumerAbandonedAsync, requestId: 75);
        var enumerator = dispatcher.GetAsyncEnumerator();

        await dispatcher.DispatchAsync(Encode(23));
        dispatcher.Complete(new SharpLinkException(
            SharpLinkErrorCode.RemoteError,
            "peer terminal"));

        Ensure(await enumerator.MoveNextAsync() && enumerator.Current == 23,
            "a peer terminal that already owns the call must retain normal buffered-drain semantics");
        var failure = await CaptureFailureAsync(enumerator.MoveNextAsync().AsTask());
        Ensure(failure is SharpLinkException { Code: SharpLinkErrorCode.RemoteError },
            "the peer terminal must surface after its preceding buffered item drains");
        Ensure(gate.ClaimCount >= 1,
            "the dispatcher should still consult the owning gate before user-visible delivery");

        await enumerator.DisposeAsync();
        PooledAsyncStreamDispatcher<int>.ClearPoolForTests();
    }

    [Test]
    public async Task ReentrantReadDuringCreditReturnMustLeaveTheNextItemBuffered()
    {
        var dispatcher = PooledAsyncStreamDispatcher<int>.Rent(default, Int32Codec.Instance);
        await using var reader = dispatcher.GetAsyncEnumerator();
        Task<bool>? nestedRead = null;
        var credited = 0;
        dispatcher.SetBytesConsumedCallback((_, _, bytes) =>
        {
            credited += bytes;
            if (credited == sizeof(int))
                nestedRead = reader.MoveNextAsync().AsTask();
        }, requestId: 79, streamId: 0);
        await dispatcher.DispatchAsync(Encode(11));
        await dispatcher.DispatchAsync(Encode(22));
        dispatcher.Complete(exception: null);

        Ensure(await reader.MoveNextAsync() && reader.Current == 11,
            "a callback cannot replace the in-flight item");
        Ensure(nestedRead is { IsCompleted: true }, "a second read cannot wait for its own callback");
        var error = await CaptureFailureAsync(nestedRead!);
        Ensure(error is InvalidOperationException && credited == sizeof(int),
            "the reader must reject the overlapping delivery without consuming another item");
        Ensure(await reader.MoveNextAsync() && reader.Current == 22 && credited == 2 * sizeof(int),
            "the next delivery must use its original item and return its credit once");
        Ensure(!await reader.MoveNextAsync(), "the buffered items must be followed by the original EOF");
    }

    [Test]
    public async Task LocalAbortShouldWaitForOwnedBufferedPublication()
    {
        PooledAsyncStreamDispatcher<int>.ClearPoolForTests();
        var dispatcher = PooledAsyncStreamDispatcher<int>.Rent(default, Int32Codec.Instance);
        var creditedBytes = 0;
        var deliveryEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseDelivery = new ManualResetEventSlim();
        dispatcher.SetBytesConsumedCallback(
            (_, _, bytes) =>
            {
                deliveryEntered.TrySetResult();
                if (!releaseDelivery.Wait(TimeSpan.FromSeconds(5)))
                    throw new TimeoutException("buffered delivery publication was not released");
                Interlocked.Add(ref creditedBytes, bytes);
            },
            requestId: 73,
            streamId: 0);
        var enumerator = dispatcher.GetAsyncEnumerator();
        await dispatcher.DispatchAsync(Encode(41));

        var delivery = Task.Run(async () =>
            await enumerator.MoveNextAsync().ConfigureAwait(false));
        await deliveryEntered.Task;

        var terminal = new SharpLinkException(
            SharpLinkErrorCode.DeadlineExceeded,
            "test deadline");
        var localAbort = (IStreamLocalAbortDispatcher)dispatcher;
        var abortEnteringDispatcher = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        dispatcher.SetBeforeProducerOperationAcquireForTests(
            () => abortEnteringDispatcher.TrySetResult());
        var abort = LongRunningTestWorker.Run(() => localAbort.CompleteLocalAbort(terminal));

        // Wait for CompleteLocalAbort to enter the dispatch-acquire path while the delivery
        // callback still owns publication. This replaces a wall-clock sleep that only guessed
        // that the competing worker had been scheduled.
        await abortEnteringDispatcher.Task;
        var abortWaitedForPublication = !abort.IsCompleted;
        dispatcher.SetBeforeProducerOperationAcquireForTests(null);

        releaseDelivery.Set();
        var delivered = await delivery;
        await abort;

        Ensure(abortWaitedForPublication,
            "a local terminal must not complete while an owned item is still publishing Current or receive credit");
        Ensure(delivered && enumerator.Current == 41,
            "the item that acquired publication ownership first must finish before the local terminal wins");
        Ensure(Volatile.Read(ref creditedBytes) == 4,
            "the winning delivery must publish its receive credit exactly once");

        var failure = await CaptureFailureAsync(enumerator.MoveNextAsync().AsTask());
        Ensure(failure is SharpLinkException { Code: SharpLinkErrorCode.DeadlineExceeded },
            "the local terminal must close every delivery after the already-owned item");

        localAbort.RetireLocalAbortBuffer();
        Ensure(Volatile.Read(ref creditedBytes) == 4,
            "retirement must not return credit twice for an item that already published");
        await enumerator.DisposeAsync();
        PooledAsyncStreamDispatcher<int>.ClearPoolForTests();
    }

    [Test]
    public async Task LocalAbortCleanupRetentionShouldOutliveEarlyConsumerDispose()
    {
        var dispatcher = PooledAsyncStreamDispatcher<int>.Rent(default, Int32Codec.Instance);
        // Observe this lease, not the process-wide int pool that unrelated tests also use.
        var returnTransitions = 0;
        dispatcher.SetAfterReturnTransitionForTests(() => Interlocked.Increment(ref returnTransitions));
        var unrelated = PooledAsyncStreamDispatcher<int>.Rent(default, Int32Codec.Instance);
        var creditedBytes = 0;
        dispatcher.SetBytesConsumedCallback(
            (_, _, bytes) => Interlocked.Add(ref creditedBytes, bytes),
            requestId: 72,
            streamId: 0);
        var enumerator = dispatcher.GetAsyncEnumerator();
        await dispatcher.DispatchAsync(Encode(7));

        var localAbort = (IStreamLocalAbortDispatcher)dispatcher;
        localAbort.CompleteLocalAbort(new SharpLinkException(
            SharpLinkErrorCode.DeadlineExceeded,
            "test deadline"));

        // Consumer disposal may race the connection's dispatch-drain continuation. It may
        // perform the one-shot buffer drain, but it must not return the dispatcher to the
        // process-wide pool before the terminal owner releases its cleanup retention.
        await enumerator.DisposeAsync();

        // A different dispatcher may return between disposal and the retention assertion.
        // Force that interleaving without depending on parallel scheduling or wall-clock waits.
        unrelated.Complete(exception: null);
        await unrelated.DisposeAsync();
        Ensure(Volatile.Read(ref creditedBytes) == 4,
            "early disposal must preserve receive credit while sharing local-abort retirement");
        Ensure(Volatile.Read(ref returnTransitions) == 0,
            "the terminal cleanup retention must keep a disposed dispatcher out of the pool");

        localAbort.RetireLocalAbortBuffer();
        Ensure(Volatile.Read(ref returnTransitions) == 1,
            "releasing terminal cleanup ownership must return the finalized dispatcher exactly once");
        Ensure(Volatile.Read(ref creditedBytes) == 4,
            "terminal cleanup must not return credit twice after early disposal");
    }

    [Test]
    public async Task RemoteTerminalShouldStillDrainBufferedItemsBeforeError()
    {
        PooledAsyncStreamDispatcher<int>.ClearPoolForTests();
        var dispatcher = PooledAsyncStreamDispatcher<int>.Rent(default, Int32Codec.Instance);
        var enumerator = dispatcher.GetAsyncEnumerator();

        await dispatcher.DispatchAsync(Encode(11));
        await dispatcher.DispatchAsync(Encode(22));
        dispatcher.Complete(new SharpLinkException(
            SharpLinkErrorCode.RemoteError,
            "peer terminal"));

        Ensure(await enumerator.MoveNextAsync() && enumerator.Current == 11,
            "a genuine peer terminal must preserve delivery of the first preceding buffered item");
        Ensure(await enumerator.MoveNextAsync() && enumerator.Current == 22,
            "a genuine peer terminal must preserve delivery of all preceding buffered items");

        var failure = await CaptureFailureAsync(enumerator.MoveNextAsync().AsTask());
        Ensure(failure is SharpLinkException { Code: SharpLinkErrorCode.RemoteError },
            "the peer terminal error must surface only after preceding buffered items drain");

        await enumerator.DisposeAsync();
        PooledAsyncStreamDispatcher<int>.ClearPoolForTests();
    }

    private static ReadOnlySequence<byte> Encode(int value)
    {
        var writer = new ArrayBufferWriter<byte>();
        Int32Codec.Instance.Serialize(in value, writer);
        return new ReadOnlySequence<byte>(writer.WrittenMemory);
    }

    private static async Task<Exception> CaptureFailureAsync(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            return exception;
        }

        throw new Exception("expected failure");
    }

    private sealed class DeadlineDeliveryGate(
        IStreamLocalAbortDispatcher localAbort,
        Exception terminal) : IStreamConsumerDeliveryGate
    {
        private int _claimCount;

        internal int ClaimCount => Volatile.Read(ref _claimCount);

        public bool TryAcceptStreamDelivery(long requestId)
        {
            Interlocked.Increment(ref _claimCount);
            localAbort.CompleteLocalAbort(terminal);
            return false;
        }

        internal ValueTask OnConsumerAbandonedAsync(
            long requestId,
            IStreamDispatchState? dispatchState)
            => ValueTask.CompletedTask;
    }

    private sealed class AlreadyTerminalDeliveryGate : IStreamConsumerDeliveryGate
    {
        private int _claimCount;

        internal int ClaimCount => Volatile.Read(ref _claimCount);

        public bool TryAcceptStreamDelivery(long requestId)
        {
            Interlocked.Increment(ref _claimCount);
            return false;
        }

        internal ValueTask OnConsumerAbandonedAsync(
            long requestId,
            IStreamDispatchState? dispatchState)
            => ValueTask.CompletedTask;
    }

    private static void Ensure(bool condition, string message)
    {
        if (!condition)
            throw new Exception(message);
    }
}
