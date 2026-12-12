namespace SharpLink.UnitTests.Runtime;

public class SharpLinkTimerChangeRaceTests
{
    [Test]
    [Arguments(false, 5)]
    [Arguments(true, 5)]
    [Arguments(false, 6)]
    [Arguments(true, 6)]
    public async Task DeadlineCrossedDuringFiniteChangeShouldCompleteWithoutAnotherTick(bool delay, int advanceSeconds)
    {
        var provider = new AdvancingOnChangeTimeProvider(TimeSpan.FromSeconds(advanceSeconds));
        var source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deadline = RpcDeadline.Create(TimeSpan.FromSeconds(5), provider);
        using var cleanup = new CancellationTokenSource();
        var wait = delay
            ? SharpLinkTimer.DelayAsync(TimeSpan.MaxValue, deadline, provider, cleanup.Token).AsTask()
            : SharpLinkTimer.WaitAsync(source.Task, deadline, provider, cleanup.Token).AsTask();

        try
        {
            Ensure(provider.FiniteChangeCount == 1, "the test must cross the finite Change window");
            Ensure(wait.IsCompleted,
                "an expiry crossed during finite Change must complete without a second clock advance");
            Ensure(!await wait, "the absolute deadline must win over the stale relative timer");
            Ensure(provider.ActiveTimerCount == 0, "the stale timer must be disposed");
            Ensure(provider.DisposeCount == 1, "the waiter must dispose its timer exactly once");
            Ensure(!source.Task.IsCompleted, "the deadline must not complete the source task");
        }
        finally
        {
            cleanup.Cancel();
            await ObserveAsync(wait);
        }
    }

    [Test]
    public async Task DeadlineCrossedDuringChunkRearmShouldCompleteWithoutAnotherTick()
    {
        var provider = new AdvancingOnChangeTimeProvider(TimeSpan.FromSeconds(5), changeNumber: 2);
        var source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deadline = RpcDeadline.Create(SharpLinkTimer.MaximumDelay + TimeSpan.FromSeconds(5), provider);
        using var cleanup = new CancellationTokenSource();
        var wait = SharpLinkTimer.WaitAsync(source.Task, deadline, provider, cleanup.Token).AsTask();

        try
        {
            Ensure(!wait.IsCompleted, "the first timer slice must leave the deadline pending");
            provider.FireAfterAdvancingWithoutTimers(SharpLinkTimer.MaximumDelay);
            Ensure(provider.FiniteChangeCount == 2, "the callback must arm the final slice");
            Ensure(!await wait.WaitAsync(TimeSpan.FromSeconds(2)),
                "an expiry crossed during callback rearm must not need another clock advance");
            Ensure(provider.ActiveTimerCount == 0, "the callback-rearmed timer must be disposed");
            Ensure(provider.DisposeCount == 1, "the callback must not take over timer disposal");
        }
        finally
        {
            cleanup.Cancel();
            await ObserveAsync(wait);
        }

        var sharedProvider = new AdvancingOnChangeTimeProvider(TimeSpan.FromSeconds(5), changeNumber: 2);
        using var scheduler = new UnaryInterceptorDeadlineScheduler(sharedProvider, shardCount: 1);
        var pool = new UnaryInterceptorDeadlineRace.RetainedPool(sharedProvider, scheduler);
        var sharedSource = new TaskCompletionSource<SharpLinkClientInvocationResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var sharedDeadline = RpcDeadline.Create(SharpLinkTimer.MaximumDelay + TimeSpan.FromSeconds(5), sharedProvider);
        var shared = pool.Rent(new(sharedSource.Task), sharedDeadline);
        var sharedReady = shared.WaitForReadyAsync().AsTask();
        Ensure(!sharedReady.IsCompleted, "shared first timer slice must leave the source pending");
        sharedProvider.FireAfterAdvancingWithoutTimers(SharpLinkTimer.MaximumDelay);
        await sharedReady.WaitAsync(TimeSpan.FromSeconds(2));
        Ensure(!shared.TryClaim(out _), "shared rearm crossing expiry must complete without another clock advance");
        shared.Dispose();
        Ensure(!sharedSource.Task.IsCompleted && sharedProvider.ActiveTimerCount == 1,
            "chunk rearm cannot complete the physical source or dispose the shared timer");
        sharedSource.SetResult(default);
        scheduler.Dispose();
        Ensure(sharedProvider.DisposeCount == 1, "the scheduler owns exactly one timer");
    }

    [Test]
    public async Task CallbackAndPostArmExpiryShouldShareOneCompletionAndOneTimerOwner()
    {
        var provider = new AdvancingOnChangeTimeProvider(TimeSpan.FromSeconds(5), fireDuringChange: true);
        var source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deadline = RpcDeadline.Create(TimeSpan.FromSeconds(5), provider);

        var expired = await SharpLinkTimer.WaitAsync(source.Task, deadline, provider);

        Ensure(!expired, "the callback and post-arm check must agree on expiry");
        Ensure(provider.CallbackCount == 1, "the test must invoke the callback during Change");
        Ensure(provider.ActiveTimerCount == 0, "the timer must be disposed after both completion attempts");
        Ensure(provider.DisposeCount == 1, "only the waiter owns disposal");

        var unaryProvider = new AdvancingOnChangeTimeProvider(TimeSpan.FromSeconds(5), fireDuringChange: true);
        var unarySource = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var unaryDeadline = RpcDeadline.Create(TimeSpan.FromSeconds(5), unaryProvider);
        Ensure(!await SharpLinkTimer.WaitForUnaryInterceptorDeadlineAsync(
            unarySource.Task, unaryDeadline, unaryProvider),
            "specialized wait preserves expiry during timer Change");
        Ensure(unaryProvider.CallbackCount == 1 && unaryProvider.ActiveTimerCount == 0 &&
            unaryProvider.DisposeCount == 1 && !unarySource.Task.IsCompleted,
            "specialized wait preserves a single timer owner and leaves physical source untouched");

        var directProvider = new AdvancingOnChangeTimeProvider(TimeSpan.FromSeconds(5), fireDuringChange: true);
        var directSource = new TaskCompletionSource<SharpLinkClientInvocationResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var directDeadline = RpcDeadline.Create(TimeSpan.FromSeconds(5), directProvider);
        using var race = new UnaryInterceptorDeadlineRace.Receipt<SharpLinkClientInvocationResult>(new(directSource.Task), directDeadline, directProvider);
        await race.WaitForReadyAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        Ensure(!race.TryClaim(out _), "the direct race must let absolute expiry win during timer Change");
        race.Dispose();
        Ensure(directProvider.CallbackCount == 1 && directProvider.ActiveTimerCount == 0 &&
            directProvider.DisposeCount == 1 && !directSource.Task.IsCompleted,
            "callback and post-arm expiry must share one timer owner");
        directSource.SetResult(default);
    }

    [Test]
    public async Task CallerCancellationBeforeFiniteChangeShouldRetainItsTokenAndAvoidTimerOwnership()
    {
        var provider = new AdvancingOnChangeTimeProvider(TimeSpan.FromSeconds(5));
        var source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deadline = RpcDeadline.Create(TimeSpan.FromSeconds(5), provider);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var failure = await ObserveAsync(
            SharpLinkTimer.WaitAsync(source.Task, deadline, provider, cancellation.Token).AsTask());

        Ensure(failure is OperationCanceledException canceled && canceled.CancellationToken == cancellation.Token,
            "pre-existing caller cancellation must retain its original token");
        Ensure(provider.FiniteChangeCount == 0 && provider.ActiveTimerCount == 0,
            "pre-existing cancellation must not create a timer");
    }

    [Test]
    public async Task SourceCompletionBeforeDeadlineShouldDisposeNormally()
    {
        var provider = new AdvancingOnChangeTimeProvider(TimeSpan.Zero);
        var source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deadline = RpcDeadline.Create(TimeSpan.FromSeconds(5), provider);
        var wait = SharpLinkTimer.WaitAsync(source.Task, deadline, provider).AsTask();

        source.SetResult();

        Ensure(await wait.WaitAsync(TimeSpan.FromSeconds(2)), "a source completed before expiry must still win");
        Ensure(provider.ActiveTimerCount == 0 && provider.DisposeCount == 1,
            "normal source completion must dispose the owned timer exactly once");

        var unaryProvider = new AdvancingOnChangeTimeProvider(TimeSpan.Zero);
        var unarySource = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var unaryDeadline = RpcDeadline.Create(TimeSpan.FromSeconds(5), unaryProvider);
        var unaryWait = SharpLinkTimer.WaitForUnaryInterceptorDeadlineAsync(
            unarySource.Task, unaryDeadline, unaryProvider).AsTask();
        unarySource.SetResult();
        Ensure(await unaryWait.WaitAsync(TimeSpan.FromSeconds(2)),
            "specialized wait preserves source success before deadline");
        Ensure(unaryProvider.ActiveTimerCount == 0 && unaryProvider.DisposeCount == 1,
            "specialized wait disposes the owned timer exactly once");

        var directProvider = new AdvancingOnChangeTimeProvider(TimeSpan.Zero);
        var directSource = new TaskCompletionSource<SharpLinkClientInvocationResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var directDeadline = RpcDeadline.Create(TimeSpan.FromSeconds(5), directProvider);
        using var race = new UnaryInterceptorDeadlineRace.Receipt<SharpLinkClientInvocationResult>(new(directSource.Task), directDeadline, directProvider);
        var ready = race.WaitForReadyAsync().AsTask();
        directSource.SetResult(new SharpLinkClientInvocationResult(73));
        await ready.WaitAsync(TimeSpan.FromSeconds(2));
        Ensure(race.TryClaim(out var result) && result.GetValue<int>() == 73,
            "the direct owner preserves the original successful source result");
        race.Dispose();
        Ensure(directProvider.ActiveTimerCount == 0 && directProvider.DisposeCount == 1,
            "the direct owner disposes its timer once on source success");
    }

    private static async Task<Exception?> ObserveAsync(Task task)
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

    private static void Ensure(bool condition, string message)
    {
        if (!condition)
            throw new Exception(message);
    }

    internal sealed class AdvancingOnChangeTimeProvider(
        TimeSpan advance,
        int changeNumber = 1,
        bool fireDuringChange = false,
        bool advanceAfterChange = false) : TimeProvider
    {
        private readonly ManualTimeProvider _inner = new();
        private TimerCallback? _callback;
        private object? _state;
        private int _finiteChangeCount;
        private int _disposeCount;
        private int _callbackCount;

        internal int ActiveTimerCount => _inner.ActiveTimerCount;
        internal long EarliestTimerTimestamp => _inner.EarliestTimerTimestamp;
        internal int FiniteChangeCount => Volatile.Read(ref _finiteChangeCount);
        internal int DisposeCount => Volatile.Read(ref _disposeCount);
        internal int CallbackCount => Volatile.Read(ref _callbackCount);
        public override long TimestampFrequency => _inner.TimestampFrequency;
        public override DateTimeOffset GetUtcNow() => _inner.GetUtcNow();
        public override long GetTimestamp() => _inner.GetTimestamp();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _callback = callback;
            _state = state;
            return new AdvancingTimer(this, _inner.CreateTimer(callback, state, dueTime, period));
        }

        internal void AdvanceScheduledTimers(TimeSpan elapsed) => _inner.Advance(elapsed);

        internal void FireAfterAdvancingWithoutTimers(TimeSpan elapsed)
        {
            _inner.AdvanceWithoutRunningTimers(elapsed);
            FireCallback();
        }

        private void FireCallback()
        {
            Interlocked.Increment(ref _callbackCount);
            (_callback ?? throw new InvalidOperationException("timer not created"))(_state);
        }

        private bool ChangeTimer(ITimer timer, TimeSpan dueTime, TimeSpan period)
        {
            var selectedChange = dueTime != Timeout.InfiniteTimeSpan &&
                Interlocked.Increment(ref _finiteChangeCount) == changeNumber;
            if (selectedChange && !advanceAfterChange)
                _inner.AdvanceWithoutRunningTimers(advance);
            var changed = timer.Change(dueTime, period);
            if (selectedChange && advanceAfterChange)
                _inner.AdvanceWithoutRunningTimers(advance);
            if (selectedChange && fireDuringChange)
                FireCallback();
            return changed;
        }

        private sealed class AdvancingTimer(AdvancingOnChangeTimeProvider owner, ITimer inner) : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period)
                => owner.ChangeTimer(inner, dueTime, period);

            public void Dispose()
            {
                Interlocked.Increment(ref owner._disposeCount);
                inner.Dispose();
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
