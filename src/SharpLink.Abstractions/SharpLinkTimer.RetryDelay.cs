using System.Runtime.CompilerServices;

namespace SharpLink.Abstractions;

internal static partial class SharpLinkTimer
{
    // The caller owns a single positive slice and awaits this private receipt once.
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    internal static async ValueTask<bool> DelaySingleOwnedWithDeadlineAsync(
        TimeSpan delay, RpcDeadline deadline, TimeProvider timeProvider, CancellationToken cancellationToken)
    {
        if (deadline.IsExpired(timeProvider) || deadline.WouldExpireBeforeOrAt(delay, timeProvider))
        {
            // Leave exact ties on the existing deadline-only path.
            return await DelayAsync(delay, deadline, timeProvider, cancellationToken).ConfigureAwait(false);
        }

        using var delayCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var delayTask = Task.Delay(delay, timeProvider, delayCancellation.Token);
        var won = false;
        try
        {
            won = await WaitForTaskOrDeadlineSignalAsync(
                delayTask, deadline, timeProvider, cancellationToken).ConfigureAwait(false);
            return won;
        }
        finally
        {
            if (!won)
            {
                // A losing physical timer is always canceled and observed by its owner.
                delayCancellation.Cancel();
                try { await delayTask.ConfigureAwait(false); }
                catch (OperationCanceledException) { }
            }
        }
    }
}
