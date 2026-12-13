namespace SharpLink.UnitTests.Runtime;

public sealed class GeneratedMoveCancellationOrderTests
{
    [Test]
    public async Task ASecondPendingMoveReportsCancellationBeforeItsOwnBlockingCallbackReturns()
    {
        var clock = new ManualTimeProvider();
        var deadline = RpcDeadline.Create(TimeSpan.FromSeconds(30), clock);
        var watchdog = TimeSpan.FromSeconds(5);
        using var caller = new CancellationTokenSource();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(caller.Token);
        using var scope = new GeneratedMoveDeadlineScope(deadline, clock, lifetime.Token);
        var first = NewSignal();
        var firstWait = ClaimAsync(first.Task);
        first.SetResult();
        if (!await firstWait.WaitAsync(watchdog))
            throw new InvalidOperationException("First move must succeed.");

        var entered = NewSignal();
        using var release = new ManualResetEventSlim();
        using var applicationRegistration = lifetime.Token.Register(() =>
        {
            entered.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(15)))
                throw new TimeoutException("The test did not release the application cancellation callback.");
        });
        var second = NewSignal();
        var secondWait = ClaimAsync(second.Task);
        var cancel = Task.Run(() => caller.Cancel());
        try
        {
            await entered.Task.WaitAsync(watchdog);
            try
            {
                await secondWait.WaitAsync(watchdog);
                throw new InvalidOperationException("Second move must report original lifetime cancellation.");
            }
            catch (OperationCanceledException exception) when (exception.CancellationToken == lifetime.Token)
            {
                if (cancel.IsCompleted || second.Task.IsCompleted || clock.GetTimestamp() != 0)
                    throw new InvalidOperationException("Logical cancel must not require a returned callback, clock advance or source retirement.");
            }
        }
        finally
        {
            release.Set();
            second.TrySetResult();
            await cancel.WaitAsync(watchdog);
        }

        async Task<bool> ClaimAsync(Task source)
        {
            await scope.WaitForReadyAsync(source).ConfigureAwait(false);
            return scope.Claim(source);
        }
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
