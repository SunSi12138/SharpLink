using System.Buffers;
using System.IO.Pipelines;
using System.Reflection;
using System.Threading.Tasks.Sources;

namespace SharpLink.UnitTests.Runtime;

public sealed class GeneratedMoveReusableWaiterTests
{
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(5);

    [Test]
    [Arguments(0)]
    [Arguments(1)]
    [Arguments(2)]
    public async Task CompletedSourceMustWinCancellationBeforeItsCallbackRuns(int outcome)
    {
        var provider = new ManualTimeProvider();
        using var caller = new CancellationTokenSource();
        using var sourceCancellation = new CancellationTokenSource();
        sourceCancellation.Cancel();
        using var scope = CreateScope(provider, caller.Token);
        var gate = new CallbackGate();
        var exited = NewSignal();
        scope.BeforeSourceCallbackForTests = gate.Block;
        scope.AfterSourceCallbackForTests = () => exited.TrySetResult();
        var source = NewSignal();
        var expected = new FormatException("source completed before caller cancellation");
        var wait = Start(scope, source.Task);
        if (outcome == 0) source.SetResult();
        else if (outcome == 1) source.SetException(expected);
        else source.SetCanceled(sourceCancellation.Token);

        try
        {
            await gate.Entered.Task.WaitAsync(Watchdog);
            Ensure(source.Task.IsCompleted && scope.HasPendingSourceCallbackForTests,
                "the source Task must be terminal while its notification callback remains held");
            caller.Cancel();
            if (outcome == 0)
                Ensure(await wait.WaitAsync(Watchdog), "the completed source must win the later caller cancellation");
            else
            {
                var failure = await CaptureFailureAsync(() => wait);
                Ensure(outcome == 1 ? ReferenceEquals(failure, expected) :
                    failure is OperationCanceledException canceled && canceled.CancellationToken == sourceCancellation.Token,
                    "the source fault or cancellation must survive the held callback and later caller cancellation");
            }

            var next = NewSignal();
            var nextFailure = await CaptureFailureAsync(() => Start(scope, next.Task));
            Ensure(nextFailure is OperationCanceledException nextCanceled && nextCanceled.CancellationToken == caller.Token,
                "sticky caller cancellation must prevent another pending registration while the old callback is live");
            Ensure(scope.HasPendingSourceCallbackForTests, "logical consumption must not clear physical callback ownership");
            next.SetResult();
        }
        finally
        {
            gate.Release.TrySetResult();
        }
        await exited.Task.WaitAsync(Watchdog);
        Ensure(!gate.TimedOut && !scope.HasPendingSourceCallbackForTests,
            "only the source callback's actual exit may clear its pending ownership");

        if (outcome == 0)
            await CompletedProducerWithHeldNotificationMustNotStartSendAfterCancellation();
    }

    private static async Task CompletedProducerWithHeldNotificationMustNotStartSendAfterCancellation()
    {
        var input = new Pipe();
        var output = new Pipe();
        await using var session = RpcSessionTestFixture.CreateSessionOverTestTransport(
            "held-terminal-producer-before-unsized-send", input.Reader, output.Writer,
            RpcSessionTestFixture.ServerOptions(), completeHandshake: false);
        RpcSessionTestFixture.CompleteHandshake(session, ProtocolV2Capabilities.FlowControl,
            streamReceiveWindowBytes: 4, connectionReceiveWindowBytes: 4);
        const long occupier = 96;
        const long request = 97;
        await session.AcquireStreamSendCreditAsync(occupier, 0, 4, CancellationToken.None);
        var protocol = (RpcSessionProtocolState)typeof(RpcSession)
            .GetField("_protocolState", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(session)!;
        var flow = protocol.FlowController!;
        using var caller = new CancellationTokenSource();
        var stream = new HeldProducer();
        var codec = new CountingUnsizedCodec();
        var originalDeadline = RpcDeadline.Create(TimeSpan.FromSeconds(30), TimeProvider.System);
        Task pump;
        using (SharpLinkCallContext.Push(new SharpLinkCallContextSnapshot(
                   session.Id, null, originalDeadline, TimeProvider.System)))
        {
            pump = new RpcSessionGeneratedServerBridge(session).PumpOutboundStreamAsync(
                request, 0, stream, codec,
                new RpcMethodDescriptor(101, 202, RpcMethodKind.ServerStreaming, true, false, false, null)
                { SupportsCancellation = true }, caller.Token).AsTask();
        }
        var notification = HoldRegisteredProducerNotification(stream.Result.Task);
        try
        {
            stream.Result.SetResult(true);
            Ensure(stream.Result.Task.IsCompletedSuccessfully && stream.CurrentReads == 0 &&
                !pump.IsCompleted && flow.SendConnectionCredit == 0,
                "hold the original successful producer notification before a distinct send could wait for credit");
            caller.Cancel();
            var terminal = await CaptureFailureAsync(() => pump);
            Ensure(terminal is OperationCanceledException canceled && canceled.CancellationToken == stream.Lifetime,
                "the next send must report original lifetime cancellation independently of the held notification");
            Ensure(stream.CurrentReads == 1 && stream.Disposals == 1,
                "claim the terminal producer item, then cancel and dispose without waiting for its notification");
            session.CompleteSendStream(request, 0, terminal);
            EnsureNoUnsentCredit();

            ReleaseProducerNotification();
            EnsureNoUnsentCredit();
            session.ApplyWindowUpdate(occupier, new ProtocolV2WindowUpdate(0, 4));
            session.CompleteSendStream(occupier, 0);
            Ensure(flow.SendConnectionCredit == 4 && flow.ActiveSendStreamCount == 0 &&
                flow.RetainedSendStreamCount == 0,
                "only the original occupied credit may return, exactly once");
        }
        finally
        {
            try { ReleaseProducerNotification(); }
            finally
            {
                await output.Reader.CompleteAsync();
                await input.Writer.CompleteAsync();
            }
        }

        void EnsureNoUnsentCredit()
            => Ensure(codec.Serializations == 0 && session.PreCreditSerializedBytes == 0 &&
                session.PreCreditSerializedWaiterCount == 0 && session.QueuedSendBytes == 0 &&
                flow.SendConnectionCredit == 0,
                "cancellation after the old producer terminal must not arm, publish, or refund the next wire send");

        void ReleaseProducerNotification() => Interlocked.Exchange(ref notification, null)?.Invoke();
    }

    private static Action? HoldRegisteredProducerNotification(Task producer)
    {
        // A second continuation cannot fence the existing one: Task may queue it
        // ahead of any inline callback. This test owns the quiet, pending Task
        // and temporarily takes its single original callback for explicit replay.
        const BindingFlags taskInternals = BindingFlags.Instance | BindingFlags.NonPublic;
        var callback = typeof(Task).GetField("m_continuationObject", taskInternals)!.GetValue(producer) as Action;
        if (callback?.Target is not SharpLinkTimer.GeneratedSourceSendScope)
            throw new InvalidOperationException("The actual pump did not attach one shared-scope producer notification.");
        typeof(Task).GetMethod("RemoveContinuation", taskInternals)!.Invoke(producer, [callback]);
        return callback;
    }

    private sealed class HeldProducer : IAsyncEnumerable<int>, IAsyncEnumerator<int>
    {
        internal readonly TaskCompletionSource<bool> Result = new();
        internal CancellationToken Lifetime;
        internal int CurrentReads, Disposals;

        public int Current { get { CurrentReads++; return 1; } }
        public IAsyncEnumerator<int> GetAsyncEnumerator(CancellationToken cancellationToken = default)
        { Lifetime = cancellationToken; return this; }
        public ValueTask<bool> MoveNextAsync() => new(Result.Task);
        public ValueTask DisposeAsync() { Disposals++; return default; }
    }

    private sealed class CountingUnsizedCodec : IRpcCodec<int>
    {
        internal int Serializations;
        public void Serialize(in int value, IBufferWriter<byte> writer)
        {
            Serializations++;
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(writer.GetSpan(4), value);
            writer.Advance(4);
        }
        public int Deserialize(in ReadOnlySequence<byte> source) => throw new NotSupportedException();
    }

    [Test]
    public async Task PublicationGateAndOldCallbackExitMustProtectTheNextGeneration()
    {
        using var scope = CreateScope(new ManualTimeProvider());
        var publication = new CallbackGate();
        var oldCallbackExit = new CallbackGate();
        var published = 0;
        var exited = 0;
        scope.AfterSourceReadinessPublishedForTests = () =>
        {
            if (Interlocked.Increment(ref published) == 1) publication.Block();
        };
        scope.AfterSourceCallbackForTests = () =>
        {
            if (Interlocked.Increment(ref exited) == 1) oldCallbackExit.Block();
        };
        var first = NewSignal();
        var second = NewSignal();
        var firstClaimed = NewSignal();
        var secondArmed = NewSignal();
        var sequence = ConsumeTwoAsync();
        first.SetResult();
        try
        {
            await publication.Entered.Task.WaitAsync(Watchdog);
            Ensure(!firstClaimed.Task.IsCompleted && !secondArmed.Task.IsCompleted,
                "the consumer must not reset readiness while the publisher still owns its publication gate");
            publication.Release.TrySetResult();
            await Task.WhenAll(oldCallbackExit.Entered.Task, secondArmed.Task).WaitAsync(Watchdog);
            Ensure(scope.HasPendingSourceCallbackForTests && !sequence.IsCompleted,
                "the second source must own a distinct pending generation while the old callback retires");
            oldCallbackExit.Release.TrySetResult();
            await oldCallbackExit.Returned.Task.WaitAsync(Watchdog);
            Ensure(scope.HasPendingSourceCallbackForTests && !sequence.IsCompleted,
                "an old callback epilogue must not clear or complete the second generation");
            second.SetResult();
            Ensure(await sequence.WaitAsync(Watchdog), "the second source must complete through its own notification");
            Ensure(!publication.TimedOut && !oldCallbackExit.TimedOut, "both controlled callback gates must be released explicitly");
        }
        finally
        {
            publication.Release.TrySetResult();
            oldCallbackExit.Release.TrySetResult();
            first.TrySetResult();
            second.TrySetResult();
        }

        async Task<bool> ConsumeTwoAsync()
        {
            await scope.WaitForReadyAsync(first.Task).ConfigureAwait(false);
            Ensure(scope.Claim(first.Task), "the first source must succeed");
            firstClaimed.TrySetResult();
            var readiness = scope.WaitForReadyAsync(second.Task);
            secondArmed.TrySetResult();
            await readiness.ConfigureAwait(false);
            return scope.Claim(second.Task);
        }
    }

    [Test]
    public async Task RepeatedOrStaleReadinessConsumptionMustNotReleaseTheNextGeneration()
    {
        using var scope = CreateScope(new ManualTimeProvider());
        var callbackExited = NewSignal();
        scope.AfterSourceCallbackForTests = () => callbackExited.TrySetResult();
        var first = NewSignal();
        var oldReadiness = scope.WaitForReadyAsync(first.Task);
        first.SetResult();
        await callbackExited.Task.WaitAsync(Watchdog);

        // Deliberate internal-handle misuse: both duplicate and stale consumption
        // must fail without releasing a later generation.
#pragma warning disable CA2012
        oldReadiness.GetAwaiter().GetResult();
        Ensure(scope.Claim(first.Task), "the first readiness must be consumable once");
        ThrowsInvalidOperation(() => oldReadiness.GetAwaiter().GetResult());
        var second = NewSignal();
        var nextReadiness = scope.WaitForReadyAsync(second.Task);
        ThrowsInvalidOperation(() => oldReadiness.GetAwaiter().GetResult());
#pragma warning restore CA2012
        Ensure(!nextReadiness.IsCompleted && scope.HasPendingSourceCallbackForTests,
            "stale consumption must leave the next readiness and physical source pending");
        second.SetResult();
        await nextReadiness.AsTask().WaitAsync(Watchdog);
        Ensure(scope.Claim(second.Task), "the valid next consumer must retain its consumption authority");
    }

    [Test]
    public async Task ClosedScopesLateCallbackMustNotAffectAnotherStream()
    {
        var provider = new ManualTimeProvider();
        using var caller = new CancellationTokenSource();
        using var oldScope = CreateScope(provider, caller.Token);
        var gate = new CallbackGate();
        var oldExited = NewSignal();
        oldScope.BeforeSourceCallbackForTests = gate.Block;
        oldScope.AfterSourceCallbackForTests = () => oldExited.TrySetResult();
        var oldSource = NewSignal();
        var oldWait = Start(oldScope, oldSource.Task);
        oldSource.SetResult();
        using var nextScope = CreateScope(provider);
        var nextSource = NewSignal();
        try
        {
            await gate.Entered.Task.WaitAsync(Watchdog);
            caller.Cancel();
            Ensure(await oldWait.WaitAsync(Watchdog), "completed old source must win before its scope closes");
            oldScope.Dispose();
            var nextWait = Start(nextScope, nextSource.Task);
            gate.Release.TrySetResult();
            await oldExited.Task.WaitAsync(Watchdog);
            Ensure(!nextWait.IsCompleted && nextScope.HasPendingSourceCallbackForTests && provider.ActiveTimerCount == 1,
                "an old closed scope's late callback must not complete, reset, or release the new stream");
            nextSource.SetResult();
            Ensure(await nextWait.WaitAsync(Watchdog), "the new stream must still complete normally");
            Ensure(!gate.TimedOut, "old callback release must be controlled by the test");
        }
        finally
        {
            gate.Release.TrySetResult();
            nextSource.TrySetResult();
        }
    }

    [Test]
    public async Task OriginalTaskMustRemainTheOnlyPhysicalValueTaskConsumer()
    {
        using var scope = CreateScope(new ManualTimeProvider());
        var source = new SingleConsumptionSource();
        var physicalTask = source.Operation.AsTask();
        var readiness = scope.WaitForReadyAsync(physicalTask);
        source.Complete();
        await readiness.AsTask().WaitAsync(Watchdog);

        Ensure(scope.Claim(physicalTask) && await physicalTask,
            "logical arbitration and the pump's Task await must both observe the original physical receipt");
        Ensure(source.RegistrationCount == 1 && source.ConsumptionCount == 1,
            "the source-backed ValueTask must be registered and consumed exactly once");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task NonDefaultContinuationFlagsMustPreserveTheirContext(bool useSchedulingContext)
    {
        using var scope = CreateScope(new ManualTimeProvider());
        var source = NewSignal();
        var readiness = scope.WaitForReadyAsync(source.Task);
        var context = new RecordingContext();
        var ambient = new AsyncLocal<string?> { Value = "registration" };
        var observed = new TaskCompletionSource<(string? Ambient, SynchronizationContext? Context)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(context);
        try
        {
            if (useSchedulingContext) readiness.GetAwaiter().OnCompleted(Consume);
            else readiness.ConfigureAwait(false).GetAwaiter().OnCompleted(Consume);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
        ambient.Value = "after-registration";
        source.SetResult();
        if (useSchedulingContext)
        {
            await context.Posted.Task.WaitAsync(Watchdog);
            Ensure(!observed.Task.IsCompleted, "a captured scheduling context must own continuation delivery");
            context.RunOne();
        }
        var observation = await observed.Task.WaitAsync(Watchdog);
        Ensure(observation.Ambient == "registration", "FlowExecutionContext must preserve the registration-time AsyncLocal");
        Ensure(useSchedulingContext ? ReferenceEquals(observation.Context, context) && context.PostCount == 1 : context.PostCount == 0,
            "UseSchedulingContext must be honored without forcing context capture on ConfigureAwait(false)");
        Ensure(scope.Claim(source.Task), "context-preserving consumption must retain the source outcome");

        void Consume()
        {
            try
            {
                readiness.GetAwaiter().GetResult();
                observed.TrySetResult((ambient.Value, SynchronizationContext.Current));
            }
            catch (Exception exception) { observed.TrySetException(exception); }
        }
    }

    private static GeneratedMoveDeadlineScope CreateScope(ManualTimeProvider provider, CancellationToken token = default)
        => new(RpcDeadline.Create(TimeSpan.FromSeconds(10), provider), provider, token);

    private static async Task<bool> Start(GeneratedMoveDeadlineScope scope, Task source)
    {
        await scope.WaitForReadyAsync(source).ConfigureAwait(false);
        return scope.Claim(source);
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task<Exception?> CaptureFailureAsync(Func<Task> start)
    {
        try { await start().WaitAsync(Watchdog); return null; }
        catch (Exception exception) { return exception; }
    }

    private static void ThrowsInvalidOperation(Action action)
    {
        try { action(); }
        catch (InvalidOperationException) { return; }
        throw new InvalidOperationException("expected rejection of duplicate or stale readiness consumption");
    }

    private static void Ensure(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class CallbackGate
    {
        internal TaskCompletionSource Entered { get; } = NewSignal();
        internal TaskCompletionSource Release { get; } = NewSignal();
        internal TaskCompletionSource Returned { get; } = NewSignal();
        internal bool TimedOut;
        internal void Block()
        {
            Entered.TrySetResult();
            TimedOut = !Release.Task.Wait(Watchdog);
            Returned.TrySetResult();
        }
    }

    private sealed class SingleConsumptionSource : IValueTaskSource<bool>
    {
        private ManualResetValueTaskSourceCore<bool> _core = new() { RunContinuationsAsynchronously = true };
        internal int RegistrationCount;
        internal int ConsumptionCount;
        internal ValueTask<bool> Operation => new(this, _core.Version);
        internal void Complete() => _core.SetResult(true);
        public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);
        public bool GetResult(short token)
        {
            if (Interlocked.Increment(ref ConsumptionCount) != 1) throw new InvalidOperationException("physical source consumed twice");
            return _core.GetResult(token);
        }
        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        {
            if (Interlocked.Increment(ref RegistrationCount) != 1) throw new InvalidOperationException("physical source registered twice");
            _core.OnCompleted(continuation, state, token, flags);
        }
    }

    private sealed class RecordingContext : SynchronizationContext
    {
        private readonly Lock _gate = new();
        private readonly Queue<(SendOrPostCallback Callback, object? State, ExecutionContext? Context)> _queue = new();
        internal TaskCompletionSource Posted { get; } = NewSignal();
        internal int PostCount;
        public override void Post(SendOrPostCallback callback, object? state)
        {
            // The core enters its captured ExecutionContext before calling Post.
            // A manual queue must retain that posting context just as a normal
            // context's queued work does; storing only the delegate would lose it.
            lock (_gate) _queue.Enqueue((callback, state, ExecutionContext.Capture()));
            Interlocked.Increment(ref PostCount);
            Posted.TrySetResult();
        }
        internal void RunOne()
        {
            (SendOrPostCallback Callback, object? State, ExecutionContext? Context) item;
            lock (_gate) item = _queue.Dequeue();
            var previous = Current;
            SetSynchronizationContext(this);
            try
            {
                if (item.Context is null) item.Callback(item.State);
                else ExecutionContext.Run(item.Context, _ => item.Callback(item.State), null);
            }
            finally { SetSynchronizationContext(previous); }
        }
    }
}
