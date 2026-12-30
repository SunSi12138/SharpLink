namespace SharpLink.Hosting;

internal static class HostedClientShutdown
{
    internal static Task Begin(Lock lifecycleGate, ref Task? stopTask, Func<Task> cleanup,
        CancellationToken cancellationToken = default)
    {
        Task shared;
        lock (lifecycleGate)
        {
            // A transport may block or reenter StopAsync in the synchronous
            // prefix of cleanup. No user code runs inline while publishing the
            // single owner. Reentrant callers join it through the same gate.
            shared = stopTask ??= Task.Run(cleanup);
        }

        // A pre-cancelled caller must still initiate cleanup, even when it
        // could complete before WaitAsync checks the cancellation token.
        return cancellationToken.IsCancellationRequested
            ? Task.FromCanceled(cancellationToken)
            : shared.WaitAsync(cancellationToken);
    }

    internal static async Task StopAndDisposeAsync<T>(T client, Func<T, ValueTask> stop)
        where T : IAsyncDisposable
    {
        try
        {
            await stop(client).ConfigureAwait(false);
        }
        catch (Exception failure)
        {
            try { await client.DisposeAsync().ConfigureAwait(false); }
            catch (Exception cleanupFailure)
            {
                // Built-in clients join their stop task again in DisposeAsync.
                if (!ReferenceEquals(failure, cleanupFailure))
                    throw new AggregateException(failure, cleanupFailure);
            }
            throw;
        }
        await client.DisposeAsync().ConfigureAwait(false);
    }
}
