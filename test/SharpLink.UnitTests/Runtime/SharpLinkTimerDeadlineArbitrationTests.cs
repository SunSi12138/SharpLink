using System.Linq;
using System.Runtime.CompilerServices;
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
        var unary = SharpLinkTimer.WaitForUnaryInterceptorDeadlineAsync(owner.Task, deadline, provider).AsTask();

        provider.AdvanceWithoutRunningTimers(TimeSpan.FromSeconds(5));
        owner.SetResult();

        Ensure(!await wait,
            "a source task that succeeds after the deadline must not replace deadline expiry");
        Ensure(!await unary && provider.ActiveTimerCount == 0,
            "the direct Unary wait must preserve expiry at the boundary and release its timer");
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
        var unary = SharpLinkTimer.WaitForUnaryInterceptorDeadlineAsync(owner.Task, deadline, provider).AsTask();

        provider.AdvanceWithoutRunningTimers(TimeSpan.FromSeconds(5));
        owner.SetException(new InvalidOperationException("late fault"));

        Ensure(!await wait,
            "a source task that faults after the deadline must not replace deadline expiry");
        Ensure(!await unary && provider.ActiveTimerCount == 0,
            "the direct Unary wait must preserve expiry at the boundary and release its timer");
    }

    [Test]
    [NotInParallel]
    public async Task DeadlineWinnerShouldObserveTheSeparateFaultedWaiter()
    {
        var fault = new InvalidOperationException("source fault during deadline resumption");
        var unobserved = 0;
        void OnUnobserved(object? sender, UnobservedTaskExceptionEventArgs args)
        {
            if (args.Exception.InnerExceptions.Any(error => ReferenceEquals(error, fault)))
                Interlocked.Increment(ref unobserved);
        }

        TaskScheduler.UnobservedTaskException += OnUnobserved;
        try
        {
            await FaultOnDeadlineResumptionAsync(fault);
            // Leave the waiter's completion stack before looking for its finalizer.
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            Ensure(Volatile.Read(ref unobserved) == 0,
                "observing the physical source must not leave a faulted WaitAsync proxy behind");
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= OnUnobserved;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task FaultOnDeadlineResumptionAsync(Exception fault)
    {
        var provider = new ManualTimeProvider();
        var budget = TimeSpan.FromSeconds(5);
        var deadline = RpcDeadline.Create(budget, provider);
        var source = new TaskCompletionSource<bool>();
        // Only the suspended timer wait captures this marker. Fault the source
        // synchronously on re-entry, after WhenAny selected the deadline and
        // before the winner inspects the source or cancels its private waiter.
        var marker = new AsyncLocal<bool>(change =>
        {
            if (change.ThreadContextChanged && change.CurrentValue)
                source.TrySetException(fault);
        });
        marker.Value = true;
        var wait = SharpLinkTimer.WaitAsync(source.Task, deadline, provider);
        marker.Value = false;
        Ensure(!wait.IsCompleted && !source.Task.IsCompleted, "both tasks must start pending");

        provider.Advance(budget);
        Ensure(!await wait.AsTask().WaitAsync(TimeSpan.FromSeconds(5)),
            "the deadline must win over the racing fault");
        Ensure(ReferenceEquals(source.Task.Exception?.InnerException, fault) && provider.ActiveTimerCount == 0,
            "the caller can independently observe the original fault after timer cleanup");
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
        var unary = SharpLinkTimer.WaitForUnaryInterceptorDeadlineAsync(owner.Task, deadline, provider).AsTask();

        provider.AdvanceWithoutRunningTimers(TimeSpan.FromSeconds(5));
        owner.SetCanceled();

        Ensure(!await wait,
            "a source task canceled after the deadline must not replace deadline expiry");
        Ensure(!await unary && provider.ActiveTimerCount == 0,
            "the direct Unary wait must preserve expiry at the boundary and release its timer");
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
        var unary = SharpLinkTimer.WaitForUnaryInterceptorDeadlineAsync(owner.Task, deadline, provider).AsTask();

        owner.SetException(expected);

        foreach (var pending in new[] { wait, unary })
        {
            try
            {
                _ = await pending;
                throw new Exception("expected source fault");
            }
            catch (InvalidOperationException exception)
            {
                Ensure(ReferenceEquals(exception, expected),
                    "a source fault before the deadline must remain the terminal outcome");
            }
        }
        Ensure(provider.ActiveTimerCount == 0, "both waits release their timers on an early fault");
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

        using var shutdown = new CancellationTokenSource();
        var relative = TimeSpan.FromSeconds(5);
        var budget = TimeSpan.FromSeconds(10);
        var liveDeadline = RpcDeadline.Create(budget, provider);
        var live = SharpLinkTimer.DelaySingleOwnedWithDeadlineAsync(
            relative, liveDeadline, provider, shutdown.Token).AsTask();
        Ensure(!live.IsCompleted && provider.ActiveTimerCount == 2,
            "the owned relative timer and deadline must both be armed");
        provider.Advance(relative);
        Ensure(await live.WaitAsync(TimeSpan.FromSeconds(3)) && provider.ActiveTimerCount == 0,
            "the earlier relative completion wins and retires the deadline timer");

        var frozenDeadline = RpcDeadline.Create(budget, provider);
        var frozen = SharpLinkTimer.DelaySingleOwnedWithDeadlineAsync(
            relative, frozenDeadline, provider, shutdown.Token).AsTask();
        Ensure(!frozen.IsCompleted && provider.ActiveTimerCount == 2,
            "the paired race must hold real timer ownership before shutdown");
        provider.AdvanceWithoutRunningTimers(budget);
        shutdown.Cancel();
        Ensure(!await frozen.WaitAsync(TimeSpan.FromSeconds(3)),
            "the frozen deadline wins over a later shutdown even before its callback fires");
        Ensure(provider.ActiveTimerCount == 0,
            "the relative delay and deadline timer must both retire before reporting terminal completion");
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
