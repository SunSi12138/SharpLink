namespace SharpLink.UnitTests.Runtime;

public sealed class GeneratedMoveDeadlineRaceTests
{
    [Test]
    public async Task PendingMovePreservesTerminalArbitrationAndReleasesTimer()
    {
        var provider = new ManualTimeProvider();
        using var lifetime = new CancellationTokenSource();
        using var sourceCancellation = new CancellationTokenSource();
        sourceCancellation.Cancel();
        var scope = default(SharpLinkTimer.GeneratedSendDeadlineScope);

        TaskCompletionSource NewSource() => new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<bool> Start(Task source, CancellationToken token = default)
            => scope.WaitAsync(source,
                RpcDeadline.Create(TimeSpan.FromSeconds(1), provider), provider, token).AsTask();

        var source = NewSource();
        var wait = Start(source.Task, lifetime.Token);
        Check(!wait.IsCompleted && provider.ActiveTimerCount == 1);
        source.SetResult();
        Check(await wait && provider.ActiveTimerCount == 0);

        source = NewSource();
        wait = Start(source.Task, lifetime.Token);
        var expected = new FormatException("physical send failure");
        source.SetException(expected);
        try { await wait; throw new Exception("expected source fault"); }
        catch (FormatException ex) when (ReferenceEquals(ex, expected)) { }
        Check(provider.ActiveTimerCount == 0);

        source = NewSource();
        wait = Start(source.Task, lifetime.Token);
        source.SetCanceled(sourceCancellation.Token);
        try { await wait; throw new Exception("expected source cancellation"); }
        catch (OperationCanceledException ex) when (ex.CancellationToken == sourceCancellation.Token) { }
        Check(provider.ActiveTimerCount == 0);

        source = NewSource();
        wait = Start(source.Task, lifetime.Token);
        lifetime.Cancel();
        try { await wait; throw new Exception("expected original caller cancellation"); }
        catch (OperationCanceledException ex) when (ex.CancellationToken == lifetime.Token) { }
        Check(provider.ActiveTimerCount == 0 && !source.Task.IsCompleted);
        source.SetResult();
        Check(await Start(source.Task, lifetime.Token)); // Already completed before observing cancellation.

        source = NewSource();
        wait = Start(source.Task);
        provider.Advance(TimeSpan.FromSeconds(1));
        Check(!await wait && !source.Task.IsCompleted && provider.ActiveTimerCount == 0);
        source.SetResult(); // The pump, not the deadline waiter, owns the physical send.

        using var lateCaller = new CancellationTokenSource();
        source = NewSource();
        wait = Start(source.Task, lateCaller.Token);
        provider.AdvanceWithoutRunningTimers(TimeSpan.FromSeconds(1));
        lateCaller.Cancel();
        Check(!await wait && provider.ActiveTimerCount == 0);
        source.SetResult();

        source = NewSource();
        wait = Start(source.Task);
        provider.AdvanceWithoutRunningTimers(TimeSpan.FromSeconds(1));
        source.SetException(expected);
        Check(!await wait && provider.ActiveTimerCount == 0);
        _ = source.Task.Exception;
    }

    private static void Check(
        bool value,
        [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(value))] string? expression = null)
    {
        if (!value)
            throw new InvalidOperationException($"Unexpected generated send deadline outcome: {expression}");
    }
}
