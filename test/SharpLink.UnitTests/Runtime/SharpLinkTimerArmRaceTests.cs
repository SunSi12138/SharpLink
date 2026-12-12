namespace SharpLink.UnitTests.Runtime;

public class SharpLinkTimerArmRaceTests
{
    [Test]
    public async Task TaskWaitShouldRecheckDeadlineAfterArmingRelativeTimeout()
    {
        var provider = new AdvancingOnFirstTimerTimeProvider(TimeSpan.FromSeconds(5));
        var owner = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deadline = RpcDeadline.Create(TimeSpan.FromSeconds(5), provider);

        var wait = SharpLinkTimer.WaitAsync(
            owner.Task,
            deadline,
            provider,
            CancellationToken.None).AsTask();

        Ensure(!await wait.WaitAsync(TimeSpan.FromSeconds(2)),
            "an absolute deadline that expires while its relative timeout is armed must win immediately");
        Ensure(provider.ActiveTimerCount == 0,
            "the stale relative timeout must be canceled after post-arm deadline arbitration");

        var unaryProvider = new AdvancingOnFirstTimerTimeProvider(TimeSpan.FromSeconds(5));
        var unarySource = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var unaryDeadline = RpcDeadline.Create(TimeSpan.FromSeconds(5), unaryProvider);
        Ensure(!await SharpLinkTimer.WaitForUnaryInterceptorDeadlineAsync(
                unarySource.Task, unaryDeadline, unaryProvider).AsTask().WaitAsync(TimeSpan.FromSeconds(2)),
            "specialized Unary wait must recheck absolute deadline after timer creation");
        Ensure(unaryProvider.ActiveTimerCount == 0 && !unarySource.Task.IsCompleted,
            "specialized timer is disposed without completing the source");

        var directProvider = new AdvancingOnFirstTimerTimeProvider(TimeSpan.FromSeconds(5));
        var directSource = new TaskCompletionSource<SharpLinkClientInvocationResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var directDeadline = RpcDeadline.Create(TimeSpan.FromSeconds(5), directProvider);
        using var race = new UnaryInterceptorDeadlineRace.Receipt<SharpLinkClientInvocationResult>(new(directSource.Task), directDeadline, directProvider);
        await race.WaitForReadyAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        Ensure(!race.TryClaim(out _), "the direct race must recheck absolute expiry after timer creation");
        race.Dispose();
        Ensure(directProvider.ActiveTimerCount == 0 && !directSource.Task.IsCompleted,
            "logical completion disposes only the timer, not the physical source");
        directSource.SetResult(default);

        var sharedProvider = new AdvancingOnFirstTimerTimeProvider(TimeSpan.FromSeconds(5));
        using var scheduler = new UnaryInterceptorDeadlineScheduler(sharedProvider, shardCount: 1);
        var pool = new UnaryInterceptorDeadlineRace.RetainedPool(sharedProvider, scheduler);
        var sharedSource = new TaskCompletionSource<SharpLinkClientInvocationResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var shared = pool.Rent(new(sharedSource.Task), RpcDeadline.Create(TimeSpan.FromSeconds(5), sharedProvider));
        await shared.WaitForReadyAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        Ensure(!shared.TryClaim(out _), "shared timer creation must recheck the frozen deadline");
        shared.Dispose();
        Ensure(sharedProvider.ActiveTimerCount == 1 && !sharedSource.Task.IsCompleted,
            "logical expiry unregisters the source while retaining the shared timer");
        sharedSource.SetResult(default);
        scheduler.Dispose();
        Ensure(sharedProvider.ActiveTimerCount == 0, "drained shared timer is disposed once");
    }

    [Test]
    public async Task TaskWaitShouldPreserveCallerCancellationBeforeTimerArmAdvancesDeadline()
    {
        var provider = new AdvancingOnFirstTimerTimeProvider(TimeSpan.FromSeconds(5));
        var owner = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deadline = RpcDeadline.Create(TimeSpan.FromSeconds(5), provider);
        using var cancellation = new CancellationTokenSource();

        cancellation.Cancel();

        var failure = await CaptureFailureAsync(
            SharpLinkTimer.WaitAsync(
                owner.Task,
                deadline,
                provider,
                cancellation.Token).AsTask());

        Ensure(
            failure is OperationCanceledException canceled &&
            canceled.CancellationToken == cancellation.Token,
            "caller cancellation that predates timer ownership must remain terminal");
    }

    [Test]
    public async Task TaskWaitShouldRebaseTimeoutAfterPartialClockAdvanceDuringTimerArm()
    {
        var provider = new AdvancingOnFirstTimerTimeProvider(TimeSpan.FromSeconds(2));
        var owner = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deadline = RpcDeadline.Create(TimeSpan.FromSeconds(5), provider);

        var wait = SharpLinkTimer.WaitAsync(
            owner.Task,
            deadline,
            provider,
            CancellationToken.None).AsTask();

        provider.Advance(TimeSpan.FromSeconds(3));

        Ensure(!await wait.WaitAsync(TimeSpan.FromSeconds(2)),
            "the owned timeout must be rebased to the remaining absolute deadline after timer creation");
        Ensure(provider.ActiveTimerCount == 0,
            "the absolute-deadline timer must be disposed after the deadline wins");

        var unaryProvider = new AdvancingOnFirstTimerTimeProvider(TimeSpan.FromSeconds(2));
        var unarySource = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var unaryDeadline = RpcDeadline.Create(TimeSpan.FromSeconds(5), unaryProvider);
        var unaryWait = SharpLinkTimer.WaitForUnaryInterceptorDeadlineAsync(
            unarySource.Task, unaryDeadline, unaryProvider).AsTask();
        unaryProvider.Advance(TimeSpan.FromSeconds(3));
        Ensure(!await unaryWait.WaitAsync(TimeSpan.FromSeconds(2)) &&
            unaryProvider.ActiveTimerCount == 0 && !unarySource.Task.IsCompleted,
            "specialized wait uses remaining budget after disarmed timer creation");

        // Consume the first receipt before a new wait starts, but leave its physical source alive.
        var nextSource = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var nextDeadline = RpcDeadline.Create(TimeSpan.FromSeconds(5), unaryProvider);
        var nextWait = SharpLinkTimer.WaitForUnaryInterceptorDeadlineAsync(
            nextSource.Task, nextDeadline, unaryProvider).AsTask();
        var late = new InvalidOperationException("late source");
        unarySource.SetException(late);
        Ensure(ReferenceEquals(await CaptureFailureAsync(unarySource.Task), late) &&
            !nextWait.IsCompleted && unaryProvider.ActiveTimerCount == 1,
            "the old source fault remains independently observable without completing the new wait");
        nextSource.SetResult();
        Ensure(await nextWait.WaitAsync(TimeSpan.FromSeconds(2)) && unaryProvider.ActiveTimerCount == 0,
            "the next wait keeps its own outcome and releases its timer");

        var directProvider = new AdvancingOnFirstTimerTimeProvider(TimeSpan.FromSeconds(2));
        var directSource = new TaskCompletionSource<SharpLinkClientInvocationResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var directDeadline = RpcDeadline.Create(TimeSpan.FromSeconds(5), directProvider);
        using var race = new UnaryInterceptorDeadlineRace.Receipt<SharpLinkClientInvocationResult>(new(directSource.Task), directDeadline, directProvider);
        var ready = race.WaitForReadyAsync().AsTask();
        directProvider.Advance(TimeSpan.FromSeconds(3));
        await ready.WaitAsync(TimeSpan.FromSeconds(2));
        Ensure(!race.TryClaim(out _), "the direct race uses the remaining frozen budget");
        race.Dispose();
        Ensure(directProvider.ActiveTimerCount == 0 && !directSource.Task.IsCompleted,
            "the direct race must detach its timer without completing the source");
        directSource.SetResult(default);

        var sharedProvider = new AdvancingOnFirstTimerTimeProvider(TimeSpan.FromSeconds(2));
        using var scheduler = new UnaryInterceptorDeadlineScheduler(sharedProvider, shardCount: 1);
        var pool = new UnaryInterceptorDeadlineRace.RetainedPool(sharedProvider, scheduler);
        var sharedSource = new TaskCompletionSource<SharpLinkClientInvocationResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var shared = pool.Rent(new(sharedSource.Task), RpcDeadline.Create(TimeSpan.FromSeconds(5), sharedProvider));
        var sharedReady = shared.WaitForReadyAsync().AsTask();
        sharedProvider.Advance(TimeSpan.FromSeconds(3));
        await sharedReady.WaitAsync(TimeSpan.FromSeconds(2));
        Ensure(!shared.TryClaim(out _), "shared timer rearm uses the original remaining budget");
        shared.Dispose();
        Ensure(!sharedSource.Task.IsCompleted, "shared timer must not complete the physical source");
        sharedSource.SetResult(default);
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

    private static void Ensure(bool condition, string message)
    {
        if (!condition)
            throw new Exception(message);
    }

    private sealed class AdvancingOnFirstTimerTimeProvider(TimeSpan advance) : TimeProvider
    {
        private readonly ManualTimeProvider _inner = new();
        private int _advanced;

        public int ActiveTimerCount => _inner.ActiveTimerCount;

        public void Advance(TimeSpan elapsed) => _inner.Advance(elapsed);

        public override long TimestampFrequency => _inner.TimestampFrequency;

        public override TimeZoneInfo LocalTimeZone => _inner.LocalTimeZone;

        public override DateTimeOffset GetUtcNow() => _inner.GetUtcNow();

        public override long GetTimestamp() => _inner.GetTimestamp();

        public override ITimer CreateTimer(
            TimerCallback callback,
            object? state,
            TimeSpan dueTime,
            TimeSpan period)
        {
            if (Interlocked.Exchange(ref _advanced, 1) == 0)
                _inner.AdvanceWithoutRunningTimers(advance);
            return _inner.CreateTimer(callback, state, dueTime, period);
        }
    }
}
