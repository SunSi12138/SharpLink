using System.Collections.Generic;
using System.Threading;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Collections.Concurrent;
using SharpLink.RollbackPlugin;

namespace SharpLink.UnitTests.Runtime;

[NotInParallel("dispatcher-pool")]
public partial class PooledAsyncStreamDispatcherTests
{
    // The fixture owns dispatcher-pool clear/count assertions; ReferenceItem cases share one closed pool.
    private static readonly TimeSpan RaceCoordinationTimeout = TimeSpan.FromSeconds(10);

    private static readonly ReadOnlySequence<byte> Payload = new(new byte[] { 1 });
    private static readonly ReadOnlySequence<byte> NullStringPayload = new(new byte[] { 255, 255, 255, 255 });

    [Test]
    public async Task RequiredClientResponseStreamMustRejectDecodedNull()
    {
        PooledAsyncStreamDispatcher<ReferenceItem>.ClearPoolForTests();
        var dispatcher = PooledAsyncStreamDispatcher<ReferenceItem>.Rent(
            default,
            new NullReferenceItemCodec());

        var failure = await CaptureDispatchFailureAsync(() => dispatcher.DispatchAsync(Payload));
        dispatcher.Complete(failure);
        await dispatcher.DisposeAsync();

        Ensure(failure is SharpLinkException { Code: SharpLinkErrorCode.DataLoss },
            "a required Client response stream item decoded as null must be DataLoss");
        PooledAsyncStreamDispatcher<ReferenceItem>.ClearPoolForTests();

        var nullableDispatcher = PooledAsyncStreamDispatcher<ReferenceItem>.Rent(
            default,
            new NullReferenceItemCodec(),
            payloadNullable: true);
        await nullableDispatcher.DispatchAsync(Payload);
        nullableDispatcher.Complete(exception: null);
        var enumerator = nullableDispatcher.GetAsyncEnumerator();
        Ensure(await enumerator.MoveNextAsync() && enumerator.Current is null,
            "an explicitly nullable Client response stream item must preserve null");
        await enumerator.DisposeAsync();
        PooledAsyncStreamDispatcher<ReferenceItem>.ClearPoolForTests();
    }

    [Test]
    public async Task RequiredServerRequestStreamMustRejectDecodedNull()
    {
        PooledAsyncStreamDispatcher<string>.ClearPoolForTests();
        var dispatcher = PooledAsyncStreamDispatcher<string>.Rent(
            default,
            RpcSessionTestFixture.RuntimeContext.Codecs);

        var failure = await CaptureDispatchFailureAsync(() => dispatcher.DispatchAsync(NullStringPayload));
        dispatcher.Complete(failure);
        await dispatcher.DisposeAsync();

        Ensure(failure is SharpLinkException { Code: SharpLinkErrorCode.DataLoss },
            "a required Server request stream item decoded as null must be DataLoss");
        PooledAsyncStreamDispatcher<string>.ClearPoolForTests();

        var nullableDispatcher = PooledAsyncStreamDispatcher<string>.Rent(
            default,
            RpcSessionTestFixture.RuntimeContext.Codecs,
            payloadNullable: true);
        await nullableDispatcher.DispatchAsync(NullStringPayload);
        nullableDispatcher.Complete(exception: null);
        var enumerator = nullableDispatcher.GetAsyncEnumerator();
        Ensure(await enumerator.MoveNextAsync() && enumerator.Current is null,
            "an explicitly nullable Server request stream item must preserve null");
        await enumerator.DisposeAsync();
        PooledAsyncStreamDispatcher<string>.ClearPoolForTests();
    }

    [Test]
    public async Task PeerStreamWakeCannotWaitForNextCodecOrResumeOnTheReader()
    {
        PooledAsyncStreamDispatcher<ReferenceItem>.ClearPoolForTests();
        using var delivered = new ManualResetEventSlim();
        var decoded = 0;
        var progress = new PeerStreamReadProgress();
        var dispatcher = PooledAsyncStreamDispatcher<ReferenceItem>.Rent(default,
            new ReferenceItemCodec(beforeDeserialize: () =>
            {
                if (++decoded == 3)
                    Ensure(delivered.Wait(RaceCoordinationTimeout),
                        "the previous item must wake its consumer even when the next codec blocks");
            }));
        dispatcher.PeerReadProgress = progress;
        var reader = dispatcher.GetAsyncEnumerator();
        progress.Report(256);
        await dispatcher.DispatchAsync(Payload);
        Ensure(await reader.MoveNextAsync(), "missing initial item");

        var consumerThread = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        await Task.Run(() =>
        {
            var pending = reader.MoveNextAsync().ConfigureAwait(false).GetAwaiter();
            Ensure(!pending.IsCompleted, "a stale progress hint must fall back to an actual wait");
            pending.UnsafeOnCompleted(() =>
            {
                try
                {
                    Ensure(pending.GetResult(), "unexpected EOF");
                    consumerThread.SetResult(Environment.CurrentManagedThreadId);
                }
                catch (Exception failure) { consumerThread.SetException(failure); }
                finally { delivered.Set(); }
            });
        }).WaitAsync(RaceCoordinationTimeout);

        var producerThread = await Task.Factory.StartNew(async () =>
        {
            var thread = Environment.CurrentManagedThreadId;
            progress.Report(192);
            await dispatcher.DispatchAsync(Payload);
            progress.Report(128);
            await dispatcher.DispatchAsync(Payload);
            return thread;
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap()
            .WaitAsync(RaceCoordinationTimeout);
        Ensure(await consumerThread.Task != producerThread, "the reader ran the consumer inline");
        dispatcher.Complete(exception: null);
        Ensure(await reader.MoveNextAsync() && !await reader.MoveNextAsync(), "tail delivery changed");
        await reader.DisposeAsync();
        Ensure(!dispatcher.HasRetainedReferencesForTests, "a pooled dispatcher retained the progress hint");
        PooledAsyncStreamDispatcher<ReferenceItem>.ClearPoolForTests();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task StalePeerReadProgressCannotMaskCancellationOrRemoteError(bool cancel)
    {
        PooledAsyncStreamDispatcher<ReferenceItem>.ClearPoolForTests();
        using var source = new CancellationTokenSource();
        var dispatcher = PooledAsyncStreamDispatcher<ReferenceItem>.Rent(default, new ReferenceItemCodec());
        var progress = new PeerStreamReadProgress();
        progress.Report(4096);
        dispatcher.PeerReadProgress = progress;
        var reader = dispatcher.GetAsyncEnumerator(source.Token);
        await dispatcher.DispatchAsync(Payload);
        Ensure(await reader.MoveNextAsync(), "missing initial item");
        var pending = reader.MoveNextAsync().AsTask();
        Ensure(!pending.IsCompleted, "a read hint is not an item");
        var error = new InvalidOperationException("remote error");
        if (cancel)
            source.Cancel();
        else
            dispatcher.Complete(error);
        var failure = await CaptureFailureAsync(pending.WaitAsync(RaceCoordinationTimeout));
        Ensure(cancel ? failure is OperationCanceledException : ReferenceEquals(failure, error),
            "the waiter lost its original terminal cause");
        await reader.DisposeAsync();
        Ensure(!dispatcher.HasRetainedReferencesForTests, "pool return must drop all progress references");

        var next = PooledAsyncStreamDispatcher<ReferenceItem>.Rent(default, new ReferenceItemCodec());
        Ensure(ReferenceEquals(dispatcher, next) && next.PeerReadProgress is null,
            "a fresh lease inherited its previous connection's progress hint");
        next.Complete(exception: null);
        await next.DisposeAsync();
        PooledAsyncStreamDispatcher<ReferenceItem>.ClearPoolForTests();
    }

    [Test]
    public async Task ConsumerCancellationTokenShouldNotMaskLeaseCancellation()
    {
        PooledAsyncStreamDispatcher<ReferenceItem>.ClearPoolForTests();
        using var leaseCancellation = new CancellationTokenSource();
        using var consumerCancellation = new CancellationTokenSource();
        var dispatcher = PooledAsyncStreamDispatcher<ReferenceItem>.Rent(
            leaseCancellation.Token,
            new ReferenceItemCodec());
        var enumerator = dispatcher.GetAsyncEnumerator(consumerCancellation.Token);
        var waiting = enumerator.MoveNextAsync().AsTask();

        leaseCancellation.Cancel();
        var completed = await Task.WhenAny(
            waiting,
            Task.Delay(TimeSpan.FromMilliseconds(250)));

        consumerCancellation.Cancel();
        _ = await CaptureFailureAsync(waiting);
        await enumerator.DisposeAsync();
        Ensure(ReferenceEquals(completed, waiting),
            "the call/lease cancellation token must remain effective when the consumer supplies another token");
        PooledAsyncStreamDispatcher<ReferenceItem>.ClearPoolForTests();
    }

    [Test]
    public async Task MoveNextAsync_PreCanceledEnumeration_CompletesAsCanceled()
    {
        PooledAsyncStreamDispatcher<ReferenceItem>.ClearPoolForTests();
        using var enumerationCancellation = new CancellationTokenSource();
        enumerationCancellation.Cancel();
        var dispatcher = PooledAsyncStreamDispatcher<ReferenceItem>.Rent(
            enumerationCancellation.Token,
            new ReferenceItemCodec());
        var enumerator = dispatcher.GetAsyncEnumerator();

        var move = enumerator.MoveNextAsync();
        Ensure(move.IsCompleted && move.IsCanceled,
            "a pre-canceled enumeration token must complete MoveNextAsync synchronously as canceled, not faulted");

        var task = enumerator.MoveNextAsync().AsTask();
        Ensure(task.IsCompleted && task.IsCanceled && !task.IsFaulted,
            "MoveNextAsync().AsTask() must observe the canceled completion for a canceled enumeration token");

        var failure = await CaptureFailureAsync(enumerator.MoveNextAsync().AsTask());
        Ensure(failure is OperationCanceledException,
            "awaiting the canceled MoveNextAsync must surface the original OperationCanceledException");

        await enumerator.DisposeAsync();
        PooledAsyncStreamDispatcher<ReferenceItem>.ClearPoolForTests();
    }

    [Test]
    public async Task MoveNextAsync_RemoteTerminalCancellation_CompletesAsCanceled()
    {
        PooledAsyncStreamDispatcher<ReferenceItem>.ClearPoolForTests();
        var dispatcher = PooledAsyncStreamDispatcher<ReferenceItem>.Rent(
            default,
            new ReferenceItemCodec());
        dispatcher.Complete(new OperationCanceledException("remote stream canceled"));
        var enumerator = dispatcher.GetAsyncEnumerator();

        var move = enumerator.MoveNextAsync();
        Ensure(move.IsCompleted && move.IsCanceled,
            "a remote terminal OperationCanceledException must complete the terminal fast path as canceled, not faulted");

        await enumerator.DisposeAsync();
        PooledAsyncStreamDispatcher<ReferenceItem>.ClearPoolForTests();
    }

    [Test]
    public async Task RegistrationRetentionShouldPreventUnregisteredDispatcherReuse()
    {
        PooledAsyncStreamDispatcher<ReferenceItem>.ClearPoolForTests();
        var first = PooledAsyncStreamDispatcher<ReferenceItem>.Rent(default, new ReferenceItemCodec());
        var registrationLease = first.RetainForRegistration();
        first.Complete(exception: null);
        await first.DisposeAsync();

        Ensure(PooledAsyncStreamDispatcher<ReferenceItem>.RetainedCountForTests == 0,
            "an unfinished async registration must retain its dispatcher lease");
        var second = PooledAsyncStreamDispatcher<ReferenceItem>.Rent(default, new ReferenceItemCodec());
        Ensure(!ReferenceEquals(first, second),
            "an unregistered dispatcher must not be reused while registration can still resume");

        first.ReleaseRegistrationRetention(registrationLease);
        Ensure(PooledAsyncStreamDispatcher<ReferenceItem>.RetainedCountForTests == 1,
            "releasing the final registration owner should make the terminal dispatcher reusable");
        second.Complete(exception: null);
        await second.DisposeAsync();
        PooledAsyncStreamDispatcher<ReferenceItem>.ClearPoolForTests();
    }

    [Test]
    public async Task RegistrationRetentionShouldAllowLateStreamManagerBindingAfterConsumerDispose()
    {
        PooledAsyncStreamDispatcher<ReferenceItem>.ClearPoolForTests();
        var decodedItems = 0;
        var manager = new StreamManager();
        var dispatcher = PooledAsyncStreamDispatcher<ReferenceItem>.Rent(
            default,
            new ReferenceItemCodec(beforeDeserialize: () => Interlocked.Increment(ref decodedItems)));
        var registrationLease = dispatcher.RetainForRegistration();
        var registrationReleased = false;
        const long requestId = 96;

        try
        {
            await dispatcher.DisposeAsync();
            Ensure(PooledAsyncStreamDispatcher<ReferenceItem>.RetainedCountForTests == 0,
                "registration retention must keep a disposed but unregistered dispatcher out of the pool");

            manager.Register(requestId, 0, dispatcher);
            await manager.DispatchChunkAsync(requestId, 0, Payload);
            Ensure(Volatile.Read(ref decodedItems) == 0,
                "late StreamManager binding after consumer disposal must close the entry before it accepts a frame");
            Ensure(manager.ActiveStreamCount == 1,
                "late registration must remain owned by StreamManager until its explicit detach");

            manager.Unregister(requestId, 0);
            Ensure(manager.ActiveStreamCount == 0 &&
                   PooledAsyncStreamDispatcher<ReferenceItem>.RetainedCountForTests == 0,
                "detach alone must not pool the dispatcher while registration retention is still held");

            dispatcher.ReleaseRegistrationRetention(registrationLease);
            registrationReleased = true;
            Ensure(PooledAsyncStreamDispatcher<ReferenceItem>.RetainedCountForTests == 1,
                "releasing the retained registration owner must return the late-bound dispatcher exactly once");
        }
        finally
        {
            manager.Unregister(requestId, 0);
            if (!registrationReleased)
                dispatcher.ReleaseRegistrationRetention(registrationLease);
            PooledAsyncStreamDispatcher<ReferenceItem>.ClearPoolForTests();
        }
    }

    [Test]
    public async Task RentResetMustFinishBeforeNewLeaseCanBeReturned()
    {
        PooledAsyncStreamDispatcher<ReferenceItem>.ClearPoolForTests();
        var codec = new ReferenceItemCodec();
        var dispatcher = PooledAsyncStreamDispatcher<ReferenceItem>.Rent(default, codec);
        var delayedOldLease = (IStreamDispatchLease)dispatcher;
        dispatcher.Complete(exception: null);
        await dispatcher.DisposeAsync();
        Ensure(PooledAsyncStreamDispatcher<ReferenceItem>.RetainedCountForTests == 1,
            "the completed old lease must begin in the pool");

        var registrationField = typeof(PooledAsyncStreamDispatcher<ReferenceItem>).GetField(
            "_enumerationCancellationRegistration",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
            ?? throw new Exception("cannot find the dispatcher cancellation registration");
        var leaseStateField = typeof(PooledAsyncStreamDispatcher<ReferenceItem>).GetField(
            "_leaseState",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
            ?? throw new Exception("cannot find the dispatcher lease state");
        using var callbackEntered = new ManualResetEventSlim();
        using var releaseCallback = new ManualResetEventSlim();
        using var cancellation = new CancellationTokenSource();
        var blockingRegistration = cancellation.Token.UnsafeRegister(
            _ =>
            {
                callbackEntered.Set();
                if (!releaseCallback.Wait(TimeSpan.FromSeconds(5)))
                    throw new TimeoutException("the blocked cancellation callback was not released");
            },
            state: null);
        registrationField.SetValue(dispatcher, blockingRegistration);
        var cancellationTask = LongRunningTestWorker.Run(cancellation.Cancel);
        Ensure(callbackEntered.Wait(TimeSpan.FromSeconds(3)),
            "the synthetic old cancellation callback must be active");

        PooledAsyncStreamDispatcher<ReferenceItem>? rented = null;
        var rentTask = LongRunningTestWorker.Run(() =>
        {
            rented = PooledAsyncStreamDispatcher<ReferenceItem>.Rent(default, codec);
        });
        Ensure(SpinWait.SpinUntil(
                () => PooledAsyncStreamDispatcher<ReferenceItem>.RetainedCountForTests == 0,
                TimeSpan.FromSeconds(3)),
            "the new rent must remove the dispatcher from the pool before reset blocks");

        var delayedReturn = LongRunningTestWorker.Run(delayedOldLease.OnDispatchesDrained);
        try
        {
            var preparingLeaseState = (long)(leaseStateField.GetValue(dispatcher)
                ?? throw new Exception("cannot read the dispatcher lease state"));
            Ensure((preparingLeaseState & 1L) == 0,
                "reset must finish while the dispatcher is still marked returned");
            await delayedReturn.WaitAsync(TimeSpan.FromSeconds(3));
        }
        finally
        {
            releaseCallback.Set();
            await Task.WhenAll(cancellationTask, rentTask, delayedReturn)
                .WaitAsync(TimeSpan.FromSeconds(3));
        }

        var activeDispatcher = rented ?? throw new Exception("the new dispatcher rent did not complete");
        Ensure(ReferenceEquals(dispatcher, activeDispatcher),
            "the new rent must own the prepared dispatcher");
        Ensure(PooledAsyncStreamDispatcher<ReferenceItem>.RetainedCountForTests == 0,
            "a delayed old return must not republish a dispatcher while its new lease is active");

        activeDispatcher.Complete(exception: null);
        await activeDispatcher.DisposeAsync();
        Ensure(PooledAsyncStreamDispatcher<ReferenceItem>.RetainedCountForTests == 1,
            "only disposal of the new lease may return the dispatcher");
        PooledAsyncStreamDispatcher<ReferenceItem>.ClearPoolForTests();
    }

    [Test]
    public async Task ConcurrentPoolLeasesShouldKeepItemsIsolated()
    {
        PooledAsyncStreamDispatcher<byte>.ClearPoolForTests();
        var codec = new ByteCodec();
        var workers = new Task[64];
        for (var worker = 0; worker < workers.Length; worker++)
        {
            workers[worker] = Task.Run(async () =>
            {
                for (var iteration = 0; iteration < 5_000; iteration++)
                {
                    var dispatcher = PooledAsyncStreamDispatcher<byte>.Rent(default, codec);
                    var enumerator = dispatcher.GetAsyncEnumerator();
                    var producer = Task.Run(async () =>
                    {
                        for (byte value = 0; value < 16; value++)
                            await dispatcher.DispatchAsync(new ReadOnlySequence<byte>(new[] { value }));
                        dispatcher.Complete(exception: null);
                    });

                    var count = 0;
                    var sum = 0;
                    while (await enumerator.MoveNextAsync())
                    {
                        count++;
                        sum += enumerator.Current;
                    }
                    await enumerator.DisposeAsync();
                    await producer;
                    Ensure(count == 16 && sum == 120,
                        $"concurrent pooled lease returned count={count}, sum={sum}");
                }
            });
        }

        await Task.WhenAll(workers);
        PooledAsyncStreamDispatcher<byte>.ClearPoolForTests();
    }

    [Test]
    public async Task ConcurrentProducerConsumerShouldDeliverEverySlotExactlyOnceAcrossLeases()
    {
        PooledAsyncStreamDispatcher<ReferenceItem>.ClearPoolForTests();
        var codec = new ReferenceItemCodec();
        for (var iteration = 0; iteration < 100_000; iteration++)
        {
            var consumedBytes = 0;
            var dispatcher = PooledAsyncStreamDispatcher<ReferenceItem>.Rent(default, codec);
            dispatcher.SetBytesConsumedCallback(
                (_, _, bytes) => Interlocked.Add(ref consumedBytes, bytes),
                iteration + 1,
                0);
            var enumerator = dispatcher.GetAsyncEnumerator();
            var producer = Task.Run(async () =>
            {
                for (var item = 0; item < 256; item++)
                    await dispatcher.DispatchAsync(Payload);
                dispatcher.Complete(exception: null);
            });

            var received = 0;
            while (await enumerator.MoveNextAsync())
                received++;
            await enumerator.DisposeAsync();
            await producer;

            Ensure(received == 256,
                $"iteration {iteration} received {received}/256 stream items (credit={consumedBytes})");
            Ensure(consumedBytes == 256,
                $"iteration {iteration} returned {consumedBytes}/256 bytes of credit");
        }
        PooledAsyncStreamDispatcher<ReferenceItem>.ClearPoolForTests();
    }

    [Test]
    public async Task CompleteAllRacingAnIdleConsumerShouldAlwaysReleaseItsWaiter()
    {
        PooledAsyncStreamDispatcher<ReferenceItem>.ClearPoolForTests();
        var codec = new ReferenceItemCodec();
        var terminal = new SharpLinkException(
            SharpLinkErrorCode.ConnectionClosed,
            "session closed");
        for (var iteration = 0; iteration < 100_000; iteration++)
        {
            var manager = new StreamManager();
            var dispatcher = PooledAsyncStreamDispatcher<ReferenceItem>.Rent(default, codec);
            manager.Register(iteration + 1, 1, dispatcher);
            var enumerator = dispatcher.GetAsyncEnumerator();
            var waiting = enumerator.MoveNextAsync().AsTask();

            manager.CompleteAll(terminal);
            try
            {
                _ = await waiting.WaitAsync(RaceCoordinationTimeout);
                throw new Exception($"iteration {iteration} unexpectedly completed without the terminal error");
            }
            catch (SharpLinkException exception) when (
                exception.Code == SharpLinkErrorCode.ConnectionClosed)
            {
            }

            await enumerator.DisposeAsync();
            Ensure(manager.ActiveStreamCount == 0,
                $"iteration {iteration} retained an active stream after CompleteAll");
        }
        PooledAsyncStreamDispatcher<ReferenceItem>.ClearPoolForTests();
    }

    [Test]
    public async Task LongStreamShouldRecycleSegmentsBeyondBufferedElementLimit()
    {
        PooledAsyncStreamDispatcher<ReferenceItem>.ClearPoolForTests();
        var dispatcher = PooledAsyncStreamDispatcher<ReferenceItem>.Rent(
            default,
            new ReferenceItemCodec());
        var enumerator = dispatcher.GetAsyncEnumerator();
        var received = 0;
        for (var batch = 0; batch < 200; batch++)
        {
            for (var item = 0; item < 100; item++)
                await dispatcher.DispatchAsync(Payload);
            for (var item = 0; item < 100; item++)
            {
                Ensure(await enumerator.MoveNextAsync(), "batched long stream ended early");
                received++;
            }
        }

        dispatcher.Complete(exception: null);
        Ensure(!await enumerator.MoveNextAsync(), "long stream should complete after all batches");
        await enumerator.DisposeAsync();

        Ensure(received == 20_000, "long streams must recycle segments instead of exhausting lifetime capacity");
        PooledAsyncStreamDispatcher<ReferenceItem>.ClearPoolForTests();
    }

    private static void Ensure(bool condition, string message)
    {
        if (!condition)
            throw new Exception(message);
    }

    private static void CompleteAndDisposeWhileAttached(ReferenceItemCodec codec)
    {
        var dispatcher = PooledAsyncStreamDispatcher<ReferenceItem>.Rent(default, codec);
        var lease = (IStreamDispatchLease)dispatcher;
        var dispatchState = new AttachedDispatchState();
        lease.BindDispatchState(dispatchState);
        dispatcher.Complete(exception: null);
        dispatcher.DisposeAsync().GetAwaiter().GetResult();
        dispatchState.Detach();
        lease.OnDispatchesDrained();
    }

    private static ValueTask<bool> CreateDirectWait(
        PooledAsyncStreamDispatcher<ReferenceItem> dispatcher)
    {
        var waitMethod = typeof(PooledAsyncStreamDispatcher<ReferenceItem>).GetMethod(
            "WaitForDataAsync",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
            ?? throw new Exception("cannot find dispatcher wait source seam");
        return (ValueTask<bool>)waitMethod.Invoke(dispatcher, null)!;
    }

    private static async Task AssertPausedMoveNextOwnerAsync(PausedMoveNextOutcome outcome)
    {
        PooledAsyncStreamDispatcher<ReferenceItem>.ClearPoolForTests();
        using var cancellation = new CancellationTokenSource();
        var first = PooledAsyncStreamDispatcher<ReferenceItem>.Rent(
            outcome == PausedMoveNextOutcome.Cancellation ? cancellation.Token : default,
            new ReferenceItemCodec());
        var enumerator = first.GetAsyncEnumerator();
        using var resultConsumed = new ManualResetEventSlim();
        using var releaseOuterContinuation = new ManualResetEventSlim();
        first.SetAfterConsumerWaitResultForTests(() =>
        {
            resultConsumed.Set();
            releaseOuterContinuation.Wait();
        });
        var pendingMove = enumerator.MoveNextAsync();
        Ensure(!pendingMove.IsCompleted, $"{outcome} must exercise a pending MoveNext");
        var move = pendingMove.AsTask();
        var expectedError = new InvalidOperationException("phase15 paused remote error");
        switch (outcome)
        {
            case PausedMoveNextOutcome.RemoteCompletion:
                first.Complete(exception: null);
                break;
            case PausedMoveNextOutcome.RemoteError:
                first.Complete(expectedError);
                break;
            case PausedMoveNextOutcome.Cancellation:
                cancellation.Cancel();
                break;
            default:
                throw new System.Diagnostics.UnreachableException();
        }

        Ensure(resultConsumed.Wait(RaceCoordinationTimeout),
            $"{outcome} must pause after wait token consumption and before outer state reads");
        await first.DisposeAsync();
        Ensure(PooledAsyncStreamDispatcher<ReferenceItem>.RetainedCountForTests == 0,
            $"{outcome} MoveNext owner must block return after GetResult while outer continuation is paused");
        var second = PooledAsyncStreamDispatcher<ReferenceItem>.Rent(
            default,
            new ReferenceItemCodec());
        Ensure(!ReferenceEquals(first, second),
            $"{outcome} must not let a new generation clear the paused continuation's terminal state");

        releaseOuterContinuation.Set();
        if (outcome == PausedMoveNextOutcome.RemoteCompletion)
        {
            Ensure(!await move.WaitAsync(RaceCoordinationTimeout),
                "normal remote completion must retain its original false result");
        }
        else
        {
            var failure = await CaptureFailureAsync(move.WaitAsync(RaceCoordinationTimeout));
            Ensure(outcome == PausedMoveNextOutcome.RemoteError
                    ? move.IsFaulted && ReferenceEquals(failure, expectedError)
                    : move.IsCanceled && failure is OperationCanceledException canceled &&
                      canceled.CancellationToken == cancellation.Token,
                $"{outcome} must retain the original terminal failure or cancellation token");
        }
        Ensure(PooledAsyncStreamDispatcher<ReferenceItem>.RetainedCountForTests == 1,
            $"{outcome} old generation may return only after MoveNext finally releases its owner");

        second.Complete(exception: null);
        await second.DisposeAsync();
        PooledAsyncStreamDispatcher<ReferenceItem>.ClearPoolForTests();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<CollectibleContinuationReferences>
        CompleteCollectibleWaitContinuationAndReturnToPoolAsync()
    {
        var loadContext = new DispatcherPluginLoadContext($"phase15-dispatcher-{Guid.NewGuid():N}");
        var loadContextReference = new WeakReference(loadContext);
        var assembly = loadContext.LoadFromAssemblyPath(typeof(RollbackMarker).Assembly.Location);
        var owner = Activator.CreateInstance(
            assembly.GetType(typeof(RollbackMarker).FullName!, throwOnError: true)!)!;
        await ExerciseCollectibleItemAsync(owner.GetType()).WaitAsync(RaceCoordinationTimeout);
        var ownerReference = new WeakReference(owner);
        var continuationOwner = owner;
        var dispatcher = PooledAsyncStreamDispatcher<ReferenceItem>.Rent(
            default,
            new ReferenceItemCodec());
        var wait = CreateDirectWait(dispatcher);
        var continuationCompleted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        Action continuation = () =>
        {
            _ = wait.GetAwaiter().GetResult();
            GC.KeepAlive(continuationOwner);
            continuationCompleted.TrySetResult();
        };
        wait.GetAwaiter().OnCompleted(continuation);
        continuation = null!;

        dispatcher.Complete(exception: null);
        await continuationCompleted.Task.WaitAsync(RaceCoordinationTimeout);
        await dispatcher.DisposeAsync();
        Ensure(PooledAsyncStreamDispatcher<ReferenceItem>.RetainedCountForTests == 1,
            "terminal dispatcher must return to the pool after its waiter completes");

        owner = null!;
        assembly = null!;
        loadContext.Unload();
        loadContext = null!;
        return new CollectibleContinuationReferences(ownerReference, loadContextReference);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Task ExerciseCollectibleItemAsync(Type itemType)
        => (Task)typeof(PooledAsyncStreamDispatcherTests)
            .GetMethod(nameof(ReadCollectibleEndOfStreamAsync),
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!
            .MakeGenericMethod(itemType).Invoke(null, null)!;

    private static async Task ReadCollectibleEndOfStreamAsync<T>()
    {
        Ensure(typeof(T).IsCollectible, "the dispatcher item type must be collectible");
        var dispatcher = PooledAsyncStreamDispatcher<T>.Rent(default, new UnusedCodec<T>());
        await using var enumerator = dispatcher.GetAsyncEnumerator();
        var move = enumerator.MoveNextAsync();
        var wasPending = !move.IsCompleted;
        var task = move.AsTask();
        var taskBacked = move.Equals(new ValueTask<bool>(task));
        dispatcher.Complete(exception: null);
        Ensure(!await task.WaitAsync(RaceCoordinationTimeout), "the physical stream must reach EOF");
        Ensure(wasPending && taskBacked, "collectible pending reads must remain Task-backed");
    }

    private sealed class UnusedCodec<T> : IRpcCodec<T>
    {
        public void Serialize(in T value, IBufferWriter<byte> buffer) => throw new NotSupportedException();

        public T Deserialize(in ReadOnlySequence<byte> buffer) => throw new NotSupportedException();
    }

    private static async Task<Exception?> CaptureFailureAsync(Task task)
    {
        try
        {
            await task;
            return null;
        }
        catch (Exception exception)
        {
            return exception;
        }
    }

    private sealed class DispatcherPluginLoadContext(string name)
        : AssemblyLoadContext(name, isCollectible: true)
    {
        protected override System.Reflection.Assembly? Load(System.Reflection.AssemblyName assemblyName)
            => null;
    }

    private readonly record struct CollectibleContinuationReferences(
        WeakReference Owner,
        WeakReference LoadContext);

    private enum PausedMoveNextOutcome : byte
    {
        RemoteCompletion,
        RemoteError,
        Cancellation
    }

    private static async Task<Exception?> CaptureDispatchFailureAsync(Func<ValueTask> dispatch)
    {
        try
        {
            await dispatch();
            return null;
        }
        catch (Exception exception)
        {
            return exception;
        }
    }

    private static bool IsFreeSegmentStackEmpty(PooledAsyncStreamDispatcher<ReferenceItem> dispatcher)
        => GetPrivateFieldInfo(dispatcher, "_freeSegments").GetValue(dispatcher) is null;

    private static object GetOnlyFreeSegment(PooledAsyncStreamDispatcher<ReferenceItem> dispatcher)
    {
        var segment = GetPrivateField(dispatcher, "_freeSegments");
        Ensure(GetPrivateFieldInfo(segment, "FreeNext").GetValue(segment) is null,
            "the test must create exactly one recycled free segment");
        return segment;
    }

    private static object[] GetFreeSegments(PooledAsyncStreamDispatcher<ReferenceItem> dispatcher)
    {
        var segments = new List<object>();
        var segment = GetPrivateFieldInfo(dispatcher, "_freeSegments").GetValue(dispatcher);
        while (segment is not null)
        {
            Ensure(!segments.Contains(segment), "the free-segment chain contains a cycle");
            segments.Add(segment);
            segment = GetPrivateFieldInfo(segment, "FreeNext").GetValue(segment);
        }
        return [.. segments];
    }

    private static bool ContainsReference(object[] candidates, object candidate)
    {
        foreach (var item in candidates)
        {
            if (ReferenceEquals(item, candidate))
                return true;
        }
        return false;
    }

    private static object GetPrivateField(object target, string fieldName)
    {
        var field = GetPrivateFieldInfo(target, fieldName);
        return field.GetValue(target)
            ?? throw new Exception($"private field {fieldName} was null");
    }

    private static System.Reflection.FieldInfo GetPrivateFieldInfo(object target, string fieldName)
        => target.GetType().GetField(
            fieldName,
            System.Reflection.BindingFlags.Instance |
            System.Reflection.BindingFlags.NonPublic |
            System.Reflection.BindingFlags.Public)
            ?? throw new Exception($"cannot find private field {fieldName}");

    private static void SeedStaleSegmentState(object segment)
    {
        var items = (ReferenceItem[])GetPrivateField(segment, "Items");
        var encodedByteCounts = (int[])GetPrivateField(segment, "EncodedByteCounts");
        var published = GetPrivateFieldInfo(segment, "Published");
        var next = GetPrivateFieldInfo(segment, "Next");

        items[0] = new ReferenceItem(new object());
        encodedByteCounts[0] = 7;
        published.SetValue(segment, 1);
        next.SetValue(segment, segment);
    }

    private static void EnsureSegmentStateWasCleared(object segment, string segmentName)
    {
        var items = (ReferenceItem[])GetPrivateField(segment, "Items");
        var encodedByteCounts = (int[])GetPrivateField(segment, "EncodedByteCounts");
        var published = GetPrivateFieldInfo(segment, "Published");
        var next = GetPrivateFieldInfo(segment, "Next");

        Ensure(items[0] is null, $"{segmentName} must clear stale item references");
        Ensure(encodedByteCounts[0] == 0, $"{segmentName} must clear stale byte counts");
        Ensure((int)(published.GetValue(segment) ?? -1) == 0,
            $"{segmentName} must reset its published count");
        Ensure(next.GetValue(segment) is null, $"{segmentName} must clear stale links");
    }

    private sealed record ReferenceItem(object Marker);

    private sealed class ReferenceItemCodec(
        object? marker = null,
        Action? beforeDeserialize = null) : IRpcCodec<ReferenceItem>
    {
        private readonly object _marker = marker ?? new object();

        public void Serialize(in ReferenceItem value, IBufferWriter<byte> buffer)
        {
            var span = buffer.GetSpan(1);
            span[0] = 1;
            buffer.Advance(1);
        }

        public ReferenceItem Deserialize(in ReadOnlySequence<byte> buffer)
        {
            beforeDeserialize?.Invoke();
            return new ReferenceItem(_marker);
        }
    }

    private sealed class ByteCodec : IRpcCodec<byte>
    {
        public void Serialize(in byte value, IBufferWriter<byte> buffer)
        {
            var span = buffer.GetSpan(1);
            span[0] = value;
            buffer.Advance(1);
        }

        public byte Deserialize(in ReadOnlySequence<byte> buffer) => buffer.FirstSpan[0];
    }

    private sealed class GatedCloseDispatchState : IStreamDispatchState
    {
        private readonly TaskCompletionSource _firstCloseEntered =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _releaseFirstClose =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly bool _blockFirstClose;
        private int _closeCount;
        private int _firstCloseReleased;
        private int _closedConcurrently;

        internal GatedCloseDispatchState(bool blockFirstClose = true)
        {
            _blockFirstClose = blockFirstClose;
        }

        internal Task FirstCloseEntered => _firstCloseEntered.Task;

        internal bool IsClosed => Volatile.Read(ref _closeCount) != 0;

        internal int CloseCount => Volatile.Read(ref _closeCount);

        internal bool WasClosedConcurrently => Volatile.Read(ref _closedConcurrently) != 0;

        public bool HasActiveDispatches => false;

        public bool IsDetached => true;

        public ValueTask WaitForDispatchesDrainedAsync() => ValueTask.CompletedTask;

        public ValueTask WaitForDetachedAsync(CancellationToken cancellationToken)
            => ValueTask.CompletedTask;

        public void Close()
        {
            if (Interlocked.Increment(ref _closeCount) != 1)
            {
                if (Volatile.Read(ref _firstCloseReleased) == 0)
                    Volatile.Write(ref _closedConcurrently, 1);
                return;
            }

            _firstCloseEntered.TrySetResult();
            if (_blockFirstClose)
                _releaseFirstClose.Task.GetAwaiter().GetResult();
        }

        internal void ReleaseFirstClose()
        {
            Volatile.Write(ref _firstCloseReleased, 1);
            _releaseFirstClose.TrySetResult();
        }
    }

    private sealed class AttachedDispatchState : IStreamDispatchState
    {
        private int _closeCount;
        private int _detached;

        internal int CloseCount => Volatile.Read(ref _closeCount);

        public bool HasActiveDispatches => false;

        public bool IsDetached => Volatile.Read(ref _detached) != 0;

        public ValueTask WaitForDispatchesDrainedAsync() => ValueTask.CompletedTask;

        public ValueTask WaitForDetachedAsync(CancellationToken cancellationToken)
            => ValueTask.CompletedTask;

        public void Close() => Interlocked.Increment(ref _closeCount);

        internal void Detach() => Volatile.Write(ref _detached, 1);
    }

    private sealed class QueuedSynchronizationContext : SynchronizationContext
    {
        private readonly ConcurrentQueue<(SendOrPostCallback Callback, object? State)> _continuations = [];
        private int _postCount;

        internal int PostCount => Volatile.Read(ref _postCount);

        public override void Post(SendOrPostCallback callback, object? state)
        {
            _continuations.Enqueue((callback, state));
            Interlocked.Increment(ref _postCount);
        }
    }

    private sealed class NullReferenceItemCodec : IRpcCodec<ReferenceItem>
    {
        public void Serialize(in ReferenceItem value, IBufferWriter<byte> buffer)
            => throw new NotSupportedException();

        public ReferenceItem Deserialize(in ReadOnlySequence<byte> buffer) => null!;
    }
}
