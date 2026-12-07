namespace SharpLink.UnitTests.Runtime;

public sealed class GeneratedMoveSharedDeadlineTests
{
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(5);

    [Test]
    public async Task CompletedSourceMustPrecedeCanceledCallerWithoutOwningTimer()
    {
        var provider = new CountingTimeProvider();
        using var caller = new CancellationTokenSource();
        using var sourceCancellation = new CancellationTokenSource();
        caller.Cancel();
        sourceCancellation.Cancel();
        using var scope = CreateScope(provider, caller.Token);

        Ensure(await Start(scope, Task.CompletedTask), "a completed source retains its pre-cancellation priority");
        var expected = new FormatException("source already failed");
        Ensure(ReferenceEquals(await CaptureFailureAsync(() => Start(scope, Task.FromException(expected))), expected),
            "a completed source fault retains its original exception");
        var failure = await CaptureFailureAsync(() => Start(scope, Task.FromCanceled(sourceCancellation.Token)));
        Ensure(failure is OperationCanceledException canceled && canceled.CancellationToken == sourceCancellation.Token,
            "an already-canceled source retains its own token");
        Ensure(provider.CreateCount == 0, "completed sources must not initialize the shared timer");
    }

    [Test]
    public async Task PreCanceledCallerMustRetainIdentityBeforeTimerCreation()
    {
        var provider = new CountingTimeProvider(createAdvance: TimeSpan.FromSeconds(10));
        using var caller = new CancellationTokenSource();
        caller.Cancel();
        using var scope = CreateScope(provider, caller.Token);
        var source = NewSource();

        var failure = await CaptureFailureAsync(() => Start(scope, source.Task));

        Ensure(failure is OperationCanceledException canceled && canceled.CancellationToken == caller.Token,
            "pre-existing caller cancellation must win before timer ownership can advance the clock");
        Ensure(provider.CreateCount == 0 && !source.Task.IsCompleted,
            "pre-cancellation must neither create a timer nor complete the physical source");
        source.SetResult();
    }

    [Test]
    public async Task MultiplePendingItemsMustShareOneTimerAndTheOriginalDeadline()
    {
        var provider = new CountingTimeProvider();
        using var caller = new CancellationTokenSource();
        using var scope = CreateScope(provider, caller.Token);
        Ensure(provider.CreateCount == 0, "constructing a scope must leave the timer lazy");

        foreach (var advanceSeconds in new[] { 2, 3 })
        {
            var source = NewSource();
            var wait = Start(scope, source.Task);
            Ensure(!wait.IsCompleted && provider.CreateCount == 1 && provider.ActiveTimerCount == 1,
                "each pending item must use the same owned timer");
            provider.Advance(TimeSpan.FromSeconds(advanceSeconds));
            source.SetResult();
            Ensure(await wait.WaitAsync(Watchdog), "a source completed before the deadline must succeed");
            Ensure(provider.DisposeCount == 0 && provider.ActiveTimerCount == 1,
                "completing an item must not dispose the stream's timer");
        }

        var heldSource = NewSource();
        var heldWait = Start(scope, heldSource.Task);
        try
        {
            provider.Advance(TimeSpan.FromSeconds(5));
            Ensure(!await heldWait.WaitAsync(Watchdog), "the third item must expire at the original ten-second deadline");
            Ensure(provider.CreateCount == 1 && !heldSource.Task.IsCompleted,
                "deadline expiry must not reset the deadline or complete physical work");
            Ensure(!caller.IsCancellationRequested, "the shared timer must not independently cancel the stream lifetime");
        }
        finally
        {
            heldSource.TrySetResult();
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task PendingSourceFaultAndCancellationMustRetainTheirIdentity(bool cancelSource)
    {
        var provider = new CountingTimeProvider();
        using var caller = new CancellationTokenSource();
        using var sourceCancellation = new CancellationTokenSource();
        sourceCancellation.Cancel();
        using var scope = CreateScope(provider, caller.Token);
        var source = NewSource();
        var wait = Start(scope, source.Task);
        var expected = new FormatException("physical MoveNext failure");
        if (cancelSource)
            source.SetCanceled(sourceCancellation.Token);
        else
            source.SetException(expected);
        var failure = await CaptureFailureAsync(() => wait);
        Ensure(cancelSource
                ? failure is OperationCanceledException canceled && canceled.CancellationToken == sourceCancellation.Token
                : ReferenceEquals(failure, expected),
            "a pending source must preserve its own cancellation token or original exception");
        Ensure(provider.CreateCount == 1, "terminal source outcomes must not rebuild the shared timer");
    }

    [Test]
    public async Task CancellationDuringTimerCreationMustNotMasqueradeAsDeadline()
    {
        using var caller = new CancellationTokenSource();
        var provider = new CountingTimeProvider(onCreate: caller.Cancel);
        using var scope = CreateScope(provider, caller.Token);
        var source = NewSource();

        var failure = await CaptureFailureAsync(() => Start(scope, source.Task));

        Ensure(failure is OperationCanceledException canceled && canceled.CancellationToken == caller.Token,
            "cancellation between the precheck and shared registration must retain its original identity");
        Ensure(provider.CreateCount == 1 && !source.Task.IsCompleted,
            "the controlled race must pass timer creation while the source remains pending");
        source.SetResult();
    }

    [Test]
    public async Task CallerCancellationMustNotCompletePhysicalWorkOrDisposeItsTokenSource()
    {
        var provider = new CountingTimeProvider();
        using var caller = new CancellationTokenSource();
        var originalToken = caller.Token;
        using var scope = CreateScope(provider, originalToken);
        var source = NewSource();
        var wait = Start(scope, source.Task);

        caller.Cancel();
        var failure = await CaptureFailureAsync(() => wait);

        Ensure(failure is OperationCanceledException canceled && canceled.CancellationToken == originalToken,
            "caller cancellation must preserve the supplied lifetime token");
        Ensure(!source.Task.IsCompleted, "logical cancellation cannot complete a non-cooperative source");
        scope.Dispose();
        Ensure(provider.DisposeCount == 1 && provider.ActiveTimerCount == 0,
            "closing the scope releases only its shared timer and registration");
        Ensure(caller.Token == originalToken, "the stream's lifetime CTS remains owned by the physical tail");
        source.SetException(new FormatException("late physical fault"));
        _ = source.Task.Exception;
    }

    [Test]
    [Arguments(0)]
    [Arguments(1)]
    [Arguments(2)]
    [Arguments(3)]
    public async Task ExpiredDeadlineMustWinWithoutTimerDispatch(int outcome)
    {
        var provider = new CountingTimeProvider();
        using var caller = new CancellationTokenSource();
        using var sourceCancellation = new CancellationTokenSource();
        sourceCancellation.Cancel();
        using var scope = CreateScope(provider, caller.Token);
        var source = NewSource();
        var wait = Start(scope, source.Task);
        provider.AdvanceWithoutRunningTimers(TimeSpan.FromSeconds(10));

        switch (outcome)
        {
            case 0: source.SetResult(); break;
            case 1: source.SetException(new FormatException("late source fault")); break;
            case 2: source.SetCanceled(sourceCancellation.Token); break;
            default: caller.Cancel(); break;
        }

        try
        {
            Ensure(!await wait.WaitAsync(Watchdog), "expiry must win over every later terminal notification");
            Ensure(provider.CallbackCount == 0, "the oracle must not depend on timer callback delivery");
            Ensure(!await Start(scope, Task.CompletedTask), "a later completed task must not revive an expired stream");
        }
        finally
        {
            source.TrySetResult();
            if (source.Task.IsFaulted)
                _ = source.Task.Exception;
        }
    }

    [Test]
    [Arguments(true, 2)]
    [Arguments(true, 5)]
    [Arguments(false, 5)]
    [Arguments(false, 6)]
    public async Task TimerArmMustPreserveTheFrozenDeadline(bool advanceDuringCreation, int advanceSeconds)
    {
        var advance = TimeSpan.FromSeconds(advanceSeconds);
        var provider = new CountingTimeProvider(
            advanceDuringCreation ? advance : TimeSpan.Zero,
            advanceDuringCreation ? TimeSpan.Zero : advance);
        using var scope = new GeneratedMoveDeadlineScope(
            RpcDeadline.Create(TimeSpan.FromSeconds(5), provider), provider, CancellationToken.None);
        var source = NewSource();
        var wait = Start(scope, source.Task);
        try
        {
            if (advanceSeconds < 5)
            {
                Ensure(!wait.IsCompleted, "partial timer creation latency must leave only the remaining deadline");
                provider.Advance(TimeSpan.FromSeconds(5 - advanceSeconds));
            }
            Ensure(!await wait.WaitAsync(Watchdog), "timer creation or Change must not extend the absolute deadline");
            Ensure(provider.CreateCount == 1 && !source.Task.IsCompleted,
                "arming races must retain one timer owner and leave physical work untouched");
        }
        finally
        {
            source.TrySetResult();
        }
    }

    [Test]
    public async Task DisposeMustReleaseOnceAndTolerateAnAlreadyCapturedTimerCallback()
    {
        var provider = new CountingTimeProvider();
        using var caller = new CancellationTokenSource();
        var applicationCancellations = 0;
        using var applicationRegistration = caller.Token.UnsafeRegister(
            _ => Interlocked.Increment(ref applicationCancellations), null);
        using var scope = CreateScope(provider, caller.Token);
        var source = NewSource();
        var wait = Start(scope, source.Task);
        source.SetResult();
        Ensure(await wait.WaitAsync(Watchdog), "the source must finish before this close race");

        scope.Dispose();
        var changesAtClose = provider.FiniteChangeCount;
        provider.AdvanceWithoutRunningTimers(TimeSpan.FromSeconds(1));
        provider.FireCapturedCallback();
        Ensure(provider.FiniteChangeCount == changesAtClose,
            "a captured callback before the deadline must not rearm a closed timer");
        provider.AdvanceWithoutRunningTimers(TimeSpan.FromSeconds(9));
        provider.FireCapturedCallback();
        caller.Cancel();
        scope.Dispose();

        Ensure(provider.CreateCount == 1 && provider.DisposeCount == 1 && provider.ActiveTimerCount == 0,
            "late callback delivery and repeated close must not acquire or release another timer");
        Ensure(caller.Token.IsCancellationRequested, "scope disposal must not dispose the lifetime CTS");
        Ensure(applicationCancellations == 1,
            "closing the framework scope must preserve the enumerator's own lifetime cancellation observers");
    }

    [Test]
    public async Task DisposalMustNotUseACustomTimersCallbackStateAsItsLock()
    {
        var provider = new CountingTimeProvider();
        using var scope = CreateScope(provider);
        var source = NewSource();
        var wait = Start(scope, source.Task);
        source.SetResult();
        Ensure(await wait.WaitAsync(Watchdog), "the physical source must complete before closing");

        Task close;
        bool finishedUnderProviderLock;
        lock (provider.CallbackState)
        {
            close = Task.Factory.StartNew(scope.Dispose, CancellationToken.None,
                TaskCreationOptions.LongRunning, TaskScheduler.Default);
            finishedUnderProviderLock = close.Wait(Watchdog);
        }
        await close.WaitAsync(Watchdog);

        Ensure(finishedUnderProviderLock && provider.DisposeCount == 1,
            "a custom timer may hold its supplied state without blocking the stream from closing");
    }

    private static GeneratedMoveDeadlineScope CreateScope(CountingTimeProvider provider, CancellationToken token = default)
        => new(RpcDeadline.Create(TimeSpan.FromSeconds(10), provider), provider, token);

    private static async Task<bool> Start(GeneratedMoveDeadlineScope scope, Task source)
    {
        await scope.WaitForReadyAsync(source).ConfigureAwait(false);
        return scope.Claim(source);
    }

    private static TaskCompletionSource NewSource()
        => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task<Exception?> CaptureFailureAsync(Func<Task> start)
    {
        try
        {
            await start().WaitAsync(Watchdog);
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
            throw new InvalidOperationException(message);
    }

    private sealed class CountingTimeProvider(
        TimeSpan createAdvance = default, TimeSpan changeAdvance = default, Action? onCreate = null) : TimeProvider
    {
        private readonly ManualTimeProvider _inner = new();
        private TimerCallback? _callback;
        private object? _callbackState;
        private int _createCount;
        private int _finiteChangeCount;
        private int _disposeCount;
        private int _callbackCount;

        internal int CreateCount => Volatile.Read(ref _createCount);
        internal int FiniteChangeCount => Volatile.Read(ref _finiteChangeCount);
        internal int DisposeCount => Volatile.Read(ref _disposeCount);
        internal int CallbackCount => Volatile.Read(ref _callbackCount);
        internal int ActiveTimerCount => _inner.ActiveTimerCount;
        internal object CallbackState => _callbackState ?? throw new InvalidOperationException("timer state not captured");
        public override long TimestampFrequency => _inner.TimestampFrequency;
        public override DateTimeOffset GetUtcNow() => _inner.GetUtcNow();
        public override long GetTimestamp() => _inner.GetTimestamp();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _callback = callback;
            _callbackState = state;
            if (Interlocked.Increment(ref _createCount) == 1)
            {
                _inner.AdvanceWithoutRunningTimers(createAdvance);
                onCreate?.Invoke();
            }
            return new CountingTimer(this, _inner.CreateTimer(OnTimer, null, dueTime, period));
        }

        internal void Advance(TimeSpan elapsed) => _inner.Advance(elapsed);
        internal void AdvanceWithoutRunningTimers(TimeSpan elapsed) => _inner.AdvanceWithoutRunningTimers(elapsed);
        internal void FireCapturedCallback() => OnTimer(null);

        private void OnTimer(object? state)
        {
            Interlocked.Increment(ref _callbackCount);
            (_callback ?? throw new InvalidOperationException("timer not created"))(_callbackState);
        }

        private bool Change(ITimer timer, TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime != Timeout.InfiniteTimeSpan && Interlocked.Increment(ref _finiteChangeCount) == 1)
                _inner.AdvanceWithoutRunningTimers(changeAdvance);
            return timer.Change(dueTime, period);
        }

        private sealed class CountingTimer(CountingTimeProvider owner, ITimer inner) : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => owner.Change(inner, dueTime, period);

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
