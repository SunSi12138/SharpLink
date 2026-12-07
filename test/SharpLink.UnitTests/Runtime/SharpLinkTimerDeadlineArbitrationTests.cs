using System.Threading;

namespace SharpLink.UnitTests.Runtime;

public class SharpLinkTimerDeadlineArbitrationTests
{
    [Test]
    public async Task TaskWaitShouldLetExpiredDeadlineWinLaterCallerCancellation()
    {
        var provider = new ManualTimeProvider();
        var owner = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = new CancellationTokenSource();
        var deadline = RpcDeadline.Create(TimeSpan.FromSeconds(5), provider);
        var wait = SharpLinkTimer.WaitAsync(
            owner.Task, deadline, provider, cancellation.Token).AsTask();

        provider.AdvanceWithoutRunningTimers(TimeSpan.FromSeconds(5));
        cancellation.Cancel();

        Ensure(!await wait,
            "an already-expired monotonic deadline must win over later caller cancellation");
    }

    [Test]
    public async Task TaskWaitShouldLetExpiredDeadlineWinLaterSuccess()
    {
        var provider = new ManualTimeProvider();
        var owner = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var deadline = RpcDeadline.Create(TimeSpan.FromSeconds(5), provider);
        var wait = SharpLinkTimer.WaitAsync(
            owner.Task, deadline, provider, CancellationToken.None).AsTask();

        provider.AdvanceWithoutRunningTimers(TimeSpan.FromSeconds(5));
        owner.SetResult();

        Ensure(!await wait,
            "a source task that succeeds after the deadline must not replace deadline expiry");
    }

    [Test]
    public async Task TaskWaitShouldLetExpiredDeadlineWinLaterFault()
    {
        var provider = new ManualTimeProvider();
        var owner = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var deadline = RpcDeadline.Create(TimeSpan.FromSeconds(5), provider);
        var wait = SharpLinkTimer.WaitAsync(
            owner.Task, deadline, provider, CancellationToken.None).AsTask();

        provider.AdvanceWithoutRunningTimers(TimeSpan.FromSeconds(5));
        owner.SetException(new InvalidOperationException("late fault"));

        Ensure(!await wait,
            "a source task that faults after the deadline must not replace deadline expiry");
    }

    [Test]
    public async Task TaskWaitShouldLetExpiredDeadlineWinLaterSourceCancellation()
    {
        var provider = new ManualTimeProvider();
        var owner = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var deadline = RpcDeadline.Create(TimeSpan.FromSeconds(5), provider);
        var wait = SharpLinkTimer.WaitAsync(
            owner.Task, deadline, provider, CancellationToken.None).AsTask();

        provider.AdvanceWithoutRunningTimers(TimeSpan.FromSeconds(5));
        owner.SetCanceled();

        Ensure(!await wait,
            "a source task canceled after the deadline must not replace deadline expiry");
    }

    [Test]
    public async Task TaskWaitShouldPreserveSourceFaultBeforeDeadline()
    {
        var provider = new ManualTimeProvider();
        var owner = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var expected = new InvalidOperationException("source won");
        var deadline = RpcDeadline.Create(TimeSpan.FromSeconds(5), provider);
        var wait = SharpLinkTimer.WaitAsync(
            owner.Task, deadline, provider, CancellationToken.None).AsTask();

        owner.SetException(expected);

        try
        {
            _ = await wait;
            throw new Exception("expected source fault");
        }
        catch (InvalidOperationException exception)
        {
            Ensure(ReferenceEquals(exception, expected),
                "a source fault before the deadline must remain the terminal outcome");
        }
    }

    [Test]
    public async Task SemaphoreWaitShouldLetExpiredDeadlineWinLaterCallerCancellation()
    {
        var provider = new ManualTimeProvider();
        using var semaphore = new SemaphoreSlim(0, 1);
        using var cancellation = new CancellationTokenSource();
        var deadline = RpcDeadline.Create(TimeSpan.FromSeconds(5), provider);
        var wait = SharpLinkTimer.WaitAsync(
            semaphore, deadline, provider, cancellation.Token).AsTask();

        provider.AdvanceWithoutRunningTimers(TimeSpan.FromSeconds(5));
        cancellation.Cancel();

        Ensure(!await wait,
            "an already-expired monotonic deadline must win over later semaphore-wait cancellation");
        Ensure(semaphore.CurrentCount == 0,
            "deadline arbitration must not leak a semaphore permit");
    }

    [Test]
    public async Task DeadlineAwareDelayShouldLetDeadlineWinAnExactBoundaryTie()
    {
        var provider = new ManualTimeProvider();
        var deadline = RpcDeadline.Create(TimeSpan.FromSeconds(5), provider);
        var delay = SharpLinkTimer.DelayAsync(
            TimeSpan.FromSeconds(5), deadline, provider, CancellationToken.None).AsTask();

        provider.Advance(TimeSpan.FromSeconds(5));

        Ensure(!await delay,
            "a blocking delay that reaches the exact deadline must not start another attempt");

        await VerifySingleTimerRetryWakeAsync(TimeSpan.FromSeconds(1), expectRetry: true);
        await VerifySingleTimerRetryWakeAsync(TimeSpan.FromSeconds(5), expectRetry: false);
        await VerifySingleTimerRetryWakeAsync(TimeSpan.FromSeconds(8), expectRetry: false);
        await VerifySingleTimerRetryWakeOnShutdownAsync(deadlineExpired: false);
        await VerifySingleTimerRetryWakeOnShutdownAsync(deadlineExpired: true);
        await VerifyRetryWakeUsesOneTimeSampleAsync();
        await VerifyRetryWakeDoesNotArmAZeroDelayAsync();
    }

    private static async Task VerifySingleTimerRetryWakeAsync(TimeSpan backoff, bool expectRetry)
    {
        var provider = new ManualTimeProvider();
        var budget = TimeSpan.FromSeconds(5);
        var deadline = RpcDeadline.Create(budget, provider);
        var wait = SharpLinkTimer.WaitForRetryWakeAsync(
            backoff, deadline, provider, CancellationToken.None).AsTask();
        var firstDue = expectRetry ? backoff : budget;

        provider.Advance(firstDue - TimeSpan.FromMilliseconds(1));
        Ensure(!wait.IsCompleted && provider.CreatedTimerCount == 1,
            "backoff and deadline must share one timer, pending until the first due time");
        provider.Advance(TimeSpan.FromMilliseconds(1));

        Ensure(await wait == expectRetry, "only backoff strictly before the deadline permits a retry");
        Ensure(provider.ActiveTimerCount == 0, "the retry wake timer must be disposed before returning");
    }

    private static async Task VerifyRetryWakeUsesOneTimeSampleAsync()
    {
        var provider = new InterruptingRetryClock(TimeSpan.FromMilliseconds(25));
        var deadline = RpcDeadline.Create(
            TimeSpan.FromMilliseconds(40), timestampNow: 0, timestampFrequency: provider.TimestampFrequency);
        var wait = SharpLinkTimer.WaitForRetryWakeAsync(
            TimeSpan.FromMilliseconds(35), deadline, provider, CancellationToken.None).AsTask();

        // A 25 ms interruption occurs on the third observation. The original
        // deadline is at 40 ms; the clock must not wake at a re-based 60 ms.
        provider.Clock.Advance(TimeSpan.FromMilliseconds(15));
        Ensure(!await wait.WaitAsync(TimeSpan.FromSeconds(1)),
            "an interruption while selecting the retry wake must not postpone the original deadline");
        Ensure(provider.Clock.ActiveTimerCount == 0, "deadline wake must dispose its timer");
    }

    private static async Task VerifyRetryWakeDoesNotArmAZeroDelayAsync()
    {
        var provider = new InterruptingRetryClock(TimeSpan.FromMicroseconds(750));
        var deadline = RpcDeadline.Create(
            TimeSpan.FromSeconds(1), timestampNow: 0, timestampFrequency: provider.TimestampFrequency);
        var wait = SharpLinkTimer.WaitForRetryWakeAsync(
            TimeSpan.FromMilliseconds(1), deadline, provider, CancellationToken.None).AsTask();

        Ensure(provider.Clock.EarliestTimerTimestamp == TimeSpan.FromMicroseconds(1750).Ticks,
            "the remaining 0.25 ms must program one positive system timer tick");
        provider.Clock.Advance(TimeSpan.FromMicroseconds(250));
        Ensure(!wait.IsCompleted, "no zero-delay wake while the positive timer is armed");
        provider.Clock.Advance(TimeSpan.FromMicroseconds(750));
        Ensure(await wait, "the retry should proceed before the original deadline");
        Ensure(provider.Clock.ActiveTimerCount == 0, "the rounded wake must dispose its timer");
    }

    private sealed class InterruptingRetryClock(TimeSpan advance) : TimeProvider
    {
        private int _reads;
        internal ManualTimeProvider Clock { get; } = new();
        public override long TimestampFrequency => Clock.TimestampFrequency;

        public override long GetTimestamp()
        {
            if (Interlocked.Increment(ref _reads) == 3)
                Clock.AdvanceWithoutRunningTimers(advance);
            return Clock.GetTimestamp();
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
            => Clock.CreateTimer(callback, state, dueTime, period);
    }

    private static async Task VerifySingleTimerRetryWakeOnShutdownAsync(bool deadlineExpired)
    {
        var provider = new ManualTimeProvider();
        var budget = TimeSpan.FromSeconds(2);
        var deadline = RpcDeadline.Create(budget, provider);
        using var shutdown = new CancellationTokenSource();
        var wait = SharpLinkTimer.WaitForRetryWakeAsync(
            TimeSpan.FromSeconds(1), deadline, provider, shutdown.Token).AsTask();

        if (deadlineExpired)
            provider.AdvanceWithoutRunningTimers(budget);
        shutdown.Cancel();

        try
        {
            Ensure(!await wait && deadlineExpired,
                "only an expired deadline wins over shutdown when the wake timer has not run");
        }
        catch (OperationCanceledException exception)
        {
            Ensure(!deadlineExpired && exception.CancellationToken == shutdown.Token,
                "shutdown before the deadline retains its token for the client to map");
        }

        Ensure(provider.ActiveTimerCount == 0, "shutdown must dispose the retry wake timer");
    }

    [Test]
    public async Task TaskWaitShouldPreserveCallerCancellationBeforeDeadline()
    {
        var provider = new ManualTimeProvider();
        var owner = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = new CancellationTokenSource();
        var deadline = RpcDeadline.Create(TimeSpan.FromSeconds(5), provider);
        var wait = SharpLinkTimer.WaitAsync(
            owner.Task, deadline, provider, cancellation.Token).AsTask();

        cancellation.Cancel();

        try
        {
            _ = await wait;
            throw new Exception("expected caller cancellation");
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static void Ensure(bool condition, string message)
    {
        if (!condition)
            throw new Exception(message);
    }
}
