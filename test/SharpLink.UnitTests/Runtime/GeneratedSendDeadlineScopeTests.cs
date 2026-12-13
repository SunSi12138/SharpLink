namespace SharpLink.UnitTests.Runtime;

public sealed class GeneratedSendDeadlineScopeTests
{
    [Test]
    public async Task RepeatedPendingSendsLeaveFinalSendOwnedByPumpOnCancellation()
    {
        var scope = default(SharpLinkTimer.GeneratedSendDeadlineScope);
        using var lifetime = new CancellationTokenSource();
        var token = lifetime.Token;
        var deadline = RpcDeadline.Create(TimeSpan.FromMinutes(1), TimeProvider.System);
        var watchdog = TimeSpan.FromSeconds(5);
        async Task<bool> Start(Task source, RpcDeadline cutoff)
        {
            try
            {
                if (!scope.TryStartWait(source, cutoff, token, out var readiness))
                    return false;
                await readiness.ConfigureAwait(false);
                return scope.Claim(source, cutoff, token);
            }
            finally { scope.EndWait(); }
        }

        try
        {
            for (var i = 0; i < 3; i++)
            {
                var source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var wait = Start(source.Task, deadline);
                if (wait.IsCompleted) throw new InvalidOperationException("A held send must stay pending.");
                source.SetResult();
                if (!await wait.WaitAsync(watchdog))
                    throw new InvalidOperationException("A send completed before the deadline must succeed.");
            }

            var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var releasePhysicalCallback = new ManualResetEventSlim();
            using var physicalCallback = token.UnsafeRegister(
                static state => ((ManualResetEventSlim)state!).Wait(), releasePhysicalCallback);
            var next = Start(held.Task, deadline);
            if (next.IsCompleted) throw new InvalidOperationException("The final held send must stay pending.");
            var cancel = Task.Run(lifetime.Cancel);
            try
            {
                try { await next.WaitAsync(watchdog); throw new InvalidOperationException("Expected lifetime cancellation."); }
                catch (OperationCanceledException ex) when (ex.CancellationToken == token) { }
                if (held.Task.IsCompleted)
                    throw new InvalidOperationException("Logical cancellation must leave the original send pending.");
            }
            finally
            {
                releasePhysicalCallback.Set();
                held.TrySetResult();
                await cancel.WaitAsync(watchdog);
            }

            var expected = new FormatException("Completed physical send.");
            try { await Start(Task.FromException(expected), deadline); throw new InvalidOperationException("Expected the original send failure."); }
            catch (FormatException ex) when (ReferenceEquals(ex, expected)) { }

            var expired = RpcDeadline.Create(TimeSpan.Zero, TimeProvider.System);
            if (await Start(held.Task, expired))
                throw new InvalidOperationException("The already expired deadline must beat completed work and cancellation.");
        }
        finally { scope.Dispose(); }
    }
}
