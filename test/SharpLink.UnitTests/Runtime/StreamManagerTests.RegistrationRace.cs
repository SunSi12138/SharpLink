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

        public void OnDispatchesDrained() => Detaches++;

        public ValueTask DispatchAsync(ReadOnlySequence<byte> payload)
        {
            Dispatches++;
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
