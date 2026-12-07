namespace SharpLink.UnitTests.Runtime;

public sealed class GeneratedSendDeadlineScopeTests
{
    [Test]
    public async Task RepeatedPendingSendsLeaveFinalSendOwnedByPumpOnCancellation()
    {
        var scope = default(SharpLinkTimer.GeneratedSendDeadlineScope);
        using var lifetime = new CancellationTokenSource();
        var clock = TimeProvider.System;
        var deadline = RpcDeadline.Create(TimeSpan.FromMinutes(1), clock);
        var watchdog = TimeSpan.FromSeconds(5);
        try
        {
            for (var i = 0; i < 3; i++)
            {
                var source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var wait = scope.WaitAsync(source.Task, deadline, clock, lifetime.Token);
                if (wait.IsCompleted) throw new InvalidOperationException("A held send must stay pending.");
                source.SetResult();
                if (!await wait.AsTask().WaitAsync(watchdog))
                    throw new InvalidOperationException("A send completed before the deadline must succeed.");
            }

            var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var next = scope.WaitAsync(held.Task, deadline, clock, lifetime.Token);
            if (next.IsCompleted) throw new InvalidOperationException("The final held send must stay pending.");
            lifetime.Cancel();
            try { await next.AsTask().WaitAsync(watchdog); throw new InvalidOperationException("Expected lifetime cancellation."); }
            catch (OperationCanceledException ex) when (ex.CancellationToken == lifetime.Token) { }
            if (held.Task.IsCompleted)
                throw new InvalidOperationException("Logical cancellation must leave the original send pending.");
            held.SetResult();
        }
        finally { scope.Dispose(); }
    }
}
