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

        public void SetBytesConsumedCallback(Action<long, ushort, int>? callback, long requestId, ushort streamId)
        {
            if (requestId == 0)
                Clears++;
            else if (!pauseDuringBinding)
                Pause();
        }

        public void BindDispatchState(IStreamDispatchState state)
        {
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
