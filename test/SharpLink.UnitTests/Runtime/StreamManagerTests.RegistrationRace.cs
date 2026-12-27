namespace SharpLink.UnitTests.Runtime;

public partial class StreamManagerTests
{
    [Test]
    public async Task LastSiblingUnregisterCannotOrphanPendingRegistration()
    {
        foreach (ushort streamId in new ushort[] { 0, 2 })
        {
            var manager = new StreamManager();
            manager.Register(801, 1, new RecordingDispatcher());
            var pending = new PendingRegistration();
            await WhileRegistrationPaused(manager, 801, streamId, pending, () => manager.Unregister(801, 1));

            await manager.DispatchChunkAsync(801, streamId, default);
            Ensure(pending.Dispatches == 1 && manager.ActiveStreamCount == 1,
                "sibling eviction must leave the newly registered stream addressable");
            manager.Unregister(801, streamId);
            Ensure(pending.Detaches == 1 && pending.Clears == 1 && manager.ActiveStreamCount == 0,
                "unregister must retire the surviving stream exactly once");
        }
    }

    [Test]
    public async Task DrainingRegistrationCompletesOriginalLeaseWithoutTouchingReplacement()
    {
        foreach (ushort streamId in new ushort[] { 0, 2 })
        {
            var manager = new StreamManager();
            var sibling = new RecordingDispatcher();
            var replacement = new RecordingDispatcher();
            manager.Register(802, 1, sibling);
            var pending = new PendingRegistration();
            await WhileRegistrationPaused(manager, 802, streamId, pending, () =>
            {
                manager.CompleteRequestStreams(802, SharpLinkErrorCode.ResourceExhausted, "rejected");
                manager.Register(802, streamId, replacement);
            });

            Ensure(pending.Completions == 1 && pending.Error is SharpLinkException
            { Code: SharpLinkErrorCode.ResourceExhausted } && ReferenceEquals(sibling.LastException, pending.Error),
                "the unpublished stream must observe the same request terminal as its sibling");
            Ensure(pending.Clears == 1 && pending.Detaches == 1 && manager.ActiveStreamCount == 1,
                "the stale registration must release its own accounting, callback and lease");
            await manager.DispatchChunkAsync(802, streamId, default);
            Ensure(replacement.DispatchCount == 1 && pending.Dispatches == 0,
                "late registration cleanup must not retire the replacement request");
            manager.CompleteRequestStreams(802, null);
            Ensure(manager.ActiveStreamCount == 0, "the replacement request must drain normally");
        }
    }

    [Test]
    public async Task RegistrationBindingCanRaceSessionAndJoinedRequestDrain()
    {
        foreach (var terminate in new[] { false, true })
        {
            var manager = new StreamManager(new RuntimeConcurrencyOptions(), null, null, null,
                maxActiveStreams: 1, activeStreamCapacityExceeded: null);
            var replacement = new RecordingDispatcher();
            var pending = new PendingRegistration(pauseDuringBinding: true);
            if (!terminate)
                pending.OnComplete = () => manager.Register(803, 2, replacement);
            var error = terminate ? new OperationCanceledException() : null;
            await WhileRegistrationPaused(manager, 803, 2, pending, () =>
            {
                if (terminate)
                    manager.CompleteAll(error);
                else
                    manager.CompleteRequestStreamsAfterDispatchesAsync(803, error).GetAwaiter().GetResult();
            });

            if (!terminate)
            {
                await manager.DispatchChunkAsync(803, 2, default);
                Ensure(replacement.DispatchCount == 1, "reentrant cleanup must be able to reuse the released quota");
                manager.Unregister(803, 2);
            }
            Ensure(pending.Completions == 1 && ReferenceEquals(pending.Error, error) &&
                pending.Detaches == 1 && pending.Clears == 1 && manager.ActiveStreamCount == 0,
                "binding must run outside the route lock and lose to either terminal exactly once");
        }
    }

    [Test]
    public async Task PreAdmissionReplayCleanupCannotUnregisterReplacement()
    {
        var manager = new StreamManager();
        var replacement = new RecordingDispatcher();
        manager.ReserveUnboundedPreAdmissionStreams(804, 1, new SharpLinkBufferWriterPool(new BufferWriterPoolOptions()));
        manager.CompleteStream(804, 1, null);
        var pending = new PendingRegistration();
        await WhileRegistrationPaused(manager, 804, 1, pending, () =>
        {
            manager.CompleteRequestStreams(804, null);
            manager.Register(804, 1, replacement);
        });

        await manager.DispatchChunkAsync(804, 1, default);
        Ensure(replacement.DispatchCount == 1 && manager.ActiveStreamCount == 1 && pending.Completions == 1,
            "completing a retained attachment must not unregister a replacement with the same stream id");
        manager.CompleteRequestStreams(804, null);
        Ensure(manager.ActiveStreamCount == 0, "the replacement must remain drainable");
    }

    [Test]
    public async Task FailedBindingRetiresCapturedStateAndLeavesPriorCreditCallbackAlone()
    {
        var manager = new StreamManager();
        // A method group requires the exact three-argument member used by 3.0.0.
        Action<long, ushort, IStreamDispatcher> register = manager.Register;
        var failed = new PendingRegistration();
        failed.Resume.TrySetResult();
        var original = new InvalidOperationException("binding failed after capturing state");
        IStreamDispatchState? captured = null;
        failed.OnBind = state =>
        {
            captured = state;
            throw original;
        };
        var priorCredit = 0;
        failed.SetBytesConsumedCallback((_, _, bytes) => priorCredit += bytes, 800, 1);

        try
        {
            register(805, 2, failed);
            throw new Exception("the binding exception was not propagated");
        }
        catch (InvalidOperationException error) when (ReferenceEquals(error, original)) { }

        Ensure(captured is { IsDetached: true, HasActiveDispatches: false } && failed.Detaches == 1 &&
            manager.ActiveStreamCount == 0, "failed binding must retire the captured state and return quota once");
        failed.Credit?.Invoke(800, 1, 17);
        Ensure(priorCredit == 17 && failed.Clears == 0, "failed binding replaced or cleared the prior callback");

        var replacement = new RecordingDispatcher();
        register(805, 2, replacement);
        await manager.DispatchChunkAsync(805, 2, default);
        manager.CompleteRequestStreams(805, null);
        Ensure(replacement.DispatchCount == 1 && replacement.CompleteCount == 1 && manager.ActiveStreamCount == 0,
            "failed binding must leave no route behind");
    }

    [Test]
    public async Task RetainedCompletionCanJoinItsOwnRequestAndReplaceTheRoute()
    {
        foreach (var peer in new[] { false, true })
        {
            foreach (ushort streamId in new ushort[] { 0, 1 })
            {
                var terminals = 0;
                var manager = new StreamManager(new RuntimeConcurrencyOptions(), null, null, (_, _) => terminals++);
                var buffers = new SharpLinkBufferWriterPool(new BufferWriterPoolOptions());
                manager.Register(806, streamId, PreAdmissionStreamDispatcher.CreateUnbounded(
                    buffers, retainUntilLocalCompletion: true));
                var child = new PendingRegistration();
                child.Resume.TrySetResult();
                var replacement = new RecordingDispatcher();
                child.OnComplete = () =>
                {
                    var drain = manager.CompleteRequestStreamsAfterDispatchesAsync(806, null);
                    // If this callback still owned the parent dispatch, waiting synchronously
                    // would deadlock. Fail immediately instead of hanging the test process.
                    Ensure(drain.IsCompletedSuccessfully, "child completion is waiting for its own parent lease");
                    drain.GetAwaiter().GetResult();
                    Ensure(child.Detaches == 0, "the mailbox must retain its child until Complete returns");
                    manager.Register(806, streamId, replacement);
                };
                manager.Register(806, streamId, child);
                var terminal = new OperationCanceledException();
                if (peer)
                    manager.CompletePeerStream(806, streamId, terminal);
                else
                    manager.CompleteStream(806, streamId, terminal);

                await manager.DispatchChunkAsync(806, streamId, default);
                Ensure(child.Completions == 1 && ReferenceEquals(child.Error, terminal) && child.Detaches == 1 &&
                    terminals == 1 && replacement.DispatchCount == 1 && manager.ActiveStreamCount == 1,
                    "retained completion must retire only the captured entry and deliver its terminal once");
                manager.CompleteRequestStreams(806, null);
                Ensure(terminals == 2 && replacement.CompleteCount == 1 && manager.ActiveStreamCount == 0,
                    "the replacement route must own an independent terminal");
            }
        }
    }

    [Test]
    public async Task SynchronousAttachmentTerminalCanJoinAndReplaceItsOwnRequest()
    {
        foreach (var retained in new[] { false, true })
            foreach (var failBinding in new[] { false, true })
                foreach (ushort streamId in new ushort[] { 0, 1, 2, 7 })
                {
                    var manager = new StreamManager();
                    var buffers = new SharpLinkBufferWriterPool(new BufferWriterPoolOptions());
                    manager.Register(807, streamId, PreAdmissionStreamDispatcher.CreateUnbounded(
                        buffers, retainUntilLocalCompletion: retained));
                    var terminal = new OperationCanceledException();
                    if (!failBinding)
                        manager.CompletePeerStream(807, streamId, terminal);

                    var child = new PendingRegistration();
                    child.Resume.TrySetResult();
                    if (failBinding)
                        child.OnBind = _ => throw terminal;
                    var replacement = new RecordingDispatcher();
                    var joinedDuringCompletion = false;
                    child.OnComplete = () =>
                    {
                        var drain = manager.CompleteRequestStreamsAfterDispatchesAsync(807, null);
                        joinedDuringCompletion = drain.IsCompletedSuccessfully && child.Detaches == 0;
                        if (drain.IsCompletedSuccessfully)
                            drain.GetAwaiter().GetResult();
                        manager.Register(807, streamId, replacement);
                    };

                    Exception? failure = null;
                    try { manager.Register(807, streamId, child); }
                    catch (Exception error) { failure = error; }
                    Ensure(ReferenceEquals(failure, failBinding ? terminal : null),
                        "configuration must preserve the original failure");
                    Ensure(joinedDuringCompletion && child.Completions == 1 && child.Detaches == 1 &&
                        ReferenceEquals(child.Error, terminal), "replay or failed attachment waited for its own parent");
                    await manager.DispatchChunkAsync(807, streamId, default);
                    Ensure(replacement.DispatchCount == 1 && manager.ActiveStreamCount == 1,
                        "attachment cleanup removed the replacement");
                    manager.CompleteRequestStreams(807, null);
                    Ensure(replacement.CompleteCount == 1 && manager.ActiveStreamCount == 0,
                        "the replacement did not drain");
                }
    }

    [Test]
    public async Task AbandonmentCanJoinAndReplaceItsRequestFromCreditOrDisposal()
    {
        foreach (var hasChild in new[] { false, true })
        {
            var replacement = new RecordingDispatcher();
            var joined = false;
            var callbacks = 0;
            StreamManager manager = null!;
            manager = new StreamManager(new RuntimeConcurrencyOptions(), null, ReturnCredit, null);
            var buffers = new SharpLinkBufferWriterPool(new BufferWriterPoolOptions());
            manager.ReserveUnboundedPreAdmissionStreams(808, 2, buffers, retainUntilLocalCompletion: true);
            var child = new DisposableChild(JoinAndReplace);
            if (hasChild)
            {
                manager.Register(808, 2, child);
                manager.CompletePeerStream(808, 2, null);
            }
            else
                await manager.DispatchChunkAsync(808, 2, new ReadOnlySequence<byte>(new byte[] { 5 }));

            manager.AbandonExistingRequestStreams(808, 2);
            Ensure(joined && callbacks == 1, "abandonment ran a callback while holding the parent dispatch");
            await manager.DispatchChunkAsync(808, 2, default);
            Ensure(replacement.DispatchCount == 1 && manager.ActiveStreamCount == 1,
                "abandonment removed a replacement with the same request and stream ids");
            manager.CompleteRequestStreams(808, null);
            Ensure(manager.ActiveStreamCount == 0, "abandonment leaked a request");

            void ReturnCredit(long requestId, ushort streamId, int count)
            {
                if (requestId == 808 && streamId == 2 && count == 1)
                    JoinAndReplace();
            }

            void JoinAndReplace()
            {
                callbacks++;
                var drain = manager.CompleteRequestStreamsAfterDispatchesAsync(808, null);
                joined = drain.IsCompletedSuccessfully;
                if (joined)
                    drain.GetAwaiter().GetResult();
                manager.Register(808, 2, replacement);
            }
        }
    }

    private sealed class DisposableChild(Action onDispose) : IStreamDispatcher, IAsyncDisposable
    {
        public ValueTask DispatchAsync(ReadOnlySequence<byte> payload) => ValueTask.CompletedTask;
        public void Complete(bool isError, string? errorMessage) { }
        public void Complete(Exception? exception) { }
        public ValueTask DisposeAsync()
        {
            onDispose();
            return ValueTask.CompletedTask;
        }
    }

    [Test]
    public async Task DuplicatePooledChildCannotStealTheFirstRoutesCreditOrCompletion()
    {
        foreach (var reservedSource in new[] { false, true })
            foreach (var reservedTarget in new[] { false, true })
                foreach (var capacity in reservedTarget ? new[] { 2 } : new[] { 1, 2 })
                {
                    var capacityExceeded = 0;
                    var sourceCredit = 0;
                    var targetCredit = 0;
                    var manager = new StreamManager(new RuntimeConcurrencyOptions(), static (_, _, _) => { },
                        (request, stream, bytes) =>
                        {
                            if (request == 809 && stream == 1)
                                sourceCredit += bytes;
                            else
                                targetCredit += bytes;
                        }, null, capacity, _ => capacityExceeded++);
                    var buffers = new SharpLinkBufferWriterPool(new BufferWriterPoolOptions());
                    if (reservedSource)
                        manager.ReserveUnboundedPreAdmissionStreams(809, 1, buffers);
                    if (reservedTarget)
                        manager.ReserveUnboundedPreAdmissionStreams(810, 1, buffers);
                    var child = PooledAsyncStreamDispatcher<int>.Rent(default, SCodecs);
                    manager.Register(809, 1, child);
                    var reader = child.GetAsyncEnumerator();
                    try
                    {
                        try
                        {
                            manager.Register(810, 1, child);
                            throw new Exception("the second registration unexpectedly succeeded");
                        }
                        catch (InvalidOperationException error) when (error.Message.Contains("already registered")) { }

                        Ensure(capacityExceeded == 0, "duplicate binding must not fault the session");
                        if (capacity > 1)
                            await VerifyReplacementAsync(expectedRemaining: 1);

                        var writer = new ArrayBufferWriter<byte>();
                        SCodecs.GetCodec<int>().Serialize(42, writer);
                        await manager.DispatchChunkAsync(809, 1, new ReadOnlySequence<byte>(writer.WrittenMemory));
                        manager.CompletePeerStream(809, 1, null);
                        Ensure(await reader.MoveNextAsync() && reader.Current == 42 && !await reader.MoveNextAsync(),
                            "the original stream did not receive its item and clean terminal");
                        Ensure(sourceCredit == writer.WrittenCount && targetCredit == 0,
                            "the failed binding stole or cleared credit on the original stream");
                        if (capacity == 1)
                            await VerifyReplacementAsync(expectedRemaining: 0);
                    }
                    finally
                    {
                        manager.CompleteAll(null);
                        await reader.DisposeAsync();
                    }

                    async Task VerifyReplacementAsync(int expectedRemaining)
                    {
                        var replacement = new RecordingDispatcher();
                        manager.Register(810, 1, replacement);
                        await manager.DispatchChunkAsync(810, 1, default);
                        manager.CompleteRequestStreams(810, null);
                        Ensure(replacement.DispatchCount == 1 && replacement.CompleteCount == 1 &&
                            manager.ActiveStreamCount == expectedRemaining,
                            "the second mailbox could not recover from a rejected binding");
                    }

                    Ensure(manager.ActiveStreamCount == 0, "duplicate binding leaked a route");
                }
    }

    [Test]
    public async Task ThrowingLastReleasePreservesTheFaultWithoutReleasingTwice()
    {
        var manager = new StreamManager();
        var child = new PendingRegistration();
        child.Resume.TrySetResult();
        var fault = new InvalidOperationException("late detach");
        child.OnDispatch = () => manager.CompleteRequestStreams(811, null);
        child.OnDetach = () => throw fault;
        manager.Register(811, 2, child);
        Exception? observed = null;
        try { await manager.DispatchChunkAsync(811, 2, default); }
        catch (Exception error) { observed = error; }
        Ensure(ReferenceEquals(observed, fault) && child.Detaches == 1 && manager.ActiveStreamCount == 0,
            "the final dispatch must not release its own lease twice after a callback failure");

        foreach (var failDetach in new[] { false, true })
        {
            var terminal = new InvalidOperationException("deferred terminal");
            var events = new List<string>();
            Exception? reported = null;
            var deferred = new StreamManager(new RuntimeConcurrencyOptions(), null, null,
                (_, _) =>
                {
                    events.Add("terminal");
                    throw terminal;
                },
                maxActiveStreams: 1,
                activeStreamCapacityExceeded: error =>
                {
                    events.Add("report");
                    reported = error;
                    throw new InvalidOperationException("report failed");
                });
            var pending = new PendingRegistration();
            pending.Resume.TrySetResult();
            pending.OnDispatch = () => deferred.CompleteRequestStreams(815, null);
            pending.OnDetach = () =>
            {
                events.Add("detach");
                if (failDetach)
                    throw fault;
            };
            deferred.Register(815, 2, pending);
            observed = null;
            try { await deferred.DispatchChunkAsync(815, 2, default); }
            catch (Exception error) { observed = error; }
            deferred.CompleteRequestStreams(815, null);
            Ensure(ReferenceEquals(observed, terminal) && ReferenceEquals(reported, terminal),
                "a reporting or detach failure replaced the deferred terminal exception");
            Ensure(events is ["terminal", "report", "detach"] && pending.Detaches == 1 &&
                pending.Completions == 1 && deferred.ActiveStreamCount == 0,
                "a throwing deferred terminal must release its lease once after reporting");
        }
    }

    [Test]
    public async Task FailedReplayStillJoinsAndReclaimsEveryItemWhenCreditThrows()
    {
        var retained = 0;
        var refunds = 0;
        var fault = new InvalidOperationException("credit failed");
        var manager = new StreamManager(new RuntimeConcurrencyOptions(), static (_, _, _) => { },
            (_, _, _) => { if (++refunds == 2) throw fault; }, null);
        manager.ReservePreAdmissionStreams(812, 1, new SharpLinkBufferWriterPool(new BufferWriterPoolOptions()),
            count => { retained += count; return true; }, count => retained -= count, static () => { });
        var drain = manager.CaptureInputStreamDrain(812, 1);
        for (var index = 0; index < 3; index++)
            await manager.DispatchChunkAsync(812, 1, new ReadOnlySequence<byte>(new byte[] { 1 }));

        try
        {
            manager.Register(812, 1, new ThrowingReplayDispatcher());
            throw new Exception("expected replay failure");
        }
        catch (AggregateException failure)
        {
            Ensure(failure.InnerExceptions.Count == 2 && failure.InnerExceptions[0] is InvalidDataException &&
                ReferenceEquals(failure.InnerExceptions[1], fault), "replay or credit error was lost");
        }
        var join = drain.CompleteAsync();
        Ensure(join.IsCompletedSuccessfully && retained == 0 && refunds == 3,
            "credit failure leaked a child dispatch, owner or refund");
        await join;
        manager.CompleteRequestStreams(812, null);
        Ensure(manager.ActiveStreamCount == 0, "replay failure leaked a route");
    }

    [Test]
    public async Task FirstInputAbandonmentCannotDrainReplacementSiblings()
    {
        foreach (var rejected in new[] { false, true })
            foreach (var replaceRequest in new[] { false, true })
                foreach (var initialCount in new[] { 1, 2 })
                {
                    var capacityExceeded = 0;
                    var manager = new StreamManager(new RuntimeConcurrencyOptions(), null, null, null,
                        maxActiveStreams: 2, activeStreamCapacityExceeded: _ => capacityExceeded++);
                    var buffers = new SharpLinkBufferWriterPool(new BufferWriterPoolOptions());
                    var replacement = new RecordingDispatcher();
                    manager.ReserveUnboundedPreAdmissionStreams(813, initialCount, buffers);
                    manager.Register(813, 1, new DisposableChild(() =>
                    {
                        if (replaceRequest)
                        {
                            manager.CompleteRequestStreams(813, null);
                            manager.ReserveUnboundedPreAdmissionStreams(813, 2, buffers);
                        }
                        else
                        {
                            manager.Unregister(813, 2);
                            manager.Register(813, 2, PreAdmissionStreamDispatcher.CreateUnbounded(buffers));
                        }
                        manager.Register(813, 2, replacement);
                    }));
                    if (rejected)
                        manager.DrainRejectedRequestStreams(813, 2);
                    else
                        manager.AbandonExistingRequestStreams(813, 2);

                    await manager.DispatchChunkAsync(813, 2, default);
                    Ensure(replacement.DispatchCount == 1 && replacement.CompleteCount == 0 &&
                        manager.ActiveStreamCount == 2 && capacityExceeded == 0,
                        "old abandonment touched a replacement or falsely reported route exhaustion");
                    var excess = new RecordingDispatcher();
                    try
                    {
                        manager.Register(813, 3, excess);
                        throw new Exception("current request exceeded route capacity without rejection");
                    }
                    catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.ResourceExhausted) { }
                    Ensure(capacityExceeded == 1 && excess.CompleteCount == 1 && manager.ActiveStreamCount == 2,
                        "current route exhaustion must still complete and report the rejected stream exactly once");
                    manager.CompleteRequestStreams(813, null);
                    Ensure(manager.ActiveStreamCount == 0, "replacement input ownership leaked");
                }

        foreach (var rejected in new[] { false, true })
        {
            var refunds = 0;
            var fault = new InvalidOperationException("first credit callback failed");
            var manager = new StreamManager(new RuntimeConcurrencyOptions(), static (_, _, _) => { },
                (_, _, _) => { if (++refunds == 1) throw fault; }, null);
            manager.ReserveUnboundedPreAdmissionStreams(814, 2,
                new SharpLinkBufferWriterPool(new BufferWriterPoolOptions()), retainUntilLocalCompletion: true);
            for (ushort streamId = 1; streamId <= 2; streamId++)
            {
                await manager.DispatchChunkAsync(814, streamId, new ReadOnlySequence<byte>(new byte[] { 1 }));
                manager.CompletePeerStream(814, streamId, null);
            }

            Exception? failure = null;
            try
            {
                if (rejected)
                    manager.DrainRejectedRequestStreams(814, 2);
                else
                    manager.AbandonExistingRequestStreams(814, 2);
            }
            catch (Exception error) { failure = error; }
            Ensure(ReferenceEquals(failure, fault) && refunds == 2 && manager.ActiveStreamCount == 0,
                "a throwing credit callback must not leave the original or a sibling registered after EOF");
        }
    }

    private static async Task WhileRegistrationPaused(StreamManager manager, long requestId, ushort streamId,
        PendingRegistration pending, Action action)
    {
        var registration = Task.Run(() => manager.Register(requestId, streamId, pending));
        try
        {
            await pending.Entered.Task.WaitAsync(RaceCoordinationTimeout);
            action();
        }
        finally
        {
            pending.Resume.TrySetResult();
            await registration.WaitAsync(RaceCoordinationTimeout);
        }
    }

    private sealed class PendingRegistration(bool pauseDuringBinding = false)
        : IStreamConsumptionAwareDispatcher, IStreamDispatchLease
    {
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Clears;
        internal int Dispatches;
        internal int Completions;
        internal int Detaches;
        internal Exception? Error;
        internal Action? OnDispatch;
        internal Action? OnDetach;
        internal Action? OnComplete;
        internal Action<IStreamDispatchState>? OnBind;
        internal Action<long, ushort, int>? Credit;

        public void SetBytesConsumedCallback(Action<long, ushort, int>? callback, long requestId, ushort streamId)
        {
            Credit = callback;
            if (requestId == 0)
                Clears++;
            else if (!pauseDuringBinding)
                Pause();
        }

        public void BindDispatchState(IStreamDispatchState state)
        {
            OnBind?.Invoke(state);
            if (pauseDuringBinding)
                Pause();
        }

        private void Pause()
        {
            Entered.TrySetResult();
            Resume.Task.WaitAsync(RaceCoordinationTimeout).GetAwaiter().GetResult();
        }

        public void OnDispatchesDrained()
        {
            Detaches++;
            OnDetach?.Invoke();
        }

        public ValueTask DispatchAsync(ReadOnlySequence<byte> payload)
        {
            Dispatches++;
            OnDispatch?.Invoke();
            return ValueTask.CompletedTask;
        }

        public ValueTask DispatchAsync(ReadOnlySequence<byte> payload, int encodedByteCount)
            => DispatchAsync(payload);

        public ValueTask DispatchAcquiredAsync(ReadOnlySequence<byte> payload, int encodedByteCount)
            => DispatchAsync(payload);

        public void Complete(bool isError, string? errorMessage)
            => Complete(isError ? new Exception(errorMessage) : null);

        public void Complete(Exception? exception)
        {
            Error = exception;
            Completions++;
            OnComplete?.Invoke();
        }
    }
}
