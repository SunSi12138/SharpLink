namespace SharpLink.Abstractions;

internal static partial class SharpLinkTimer
{
    // The pump retains unfinished physical work before exposing timeout/cancellation. Race
    // the actual source directly: wrapping it in WaitAsync on a second, linked CTS would
    // just add a second cancellation registration and a proxy task for each pending operation.
    internal static async ValueTask<bool> WaitForGeneratedStreamOperationAsync(
        Task task, RpcDeadline deadline, TimeProvider timeProvider, CancellationToken cancellationToken)
    {
        if (deadline.IsExpired(timeProvider))
            return false;
        if (task.IsCompleted)
            return await ClaimTaskCompletionAsync(task, deadline, timeProvider).ConfigureAwait(false);

        cancellationToken.ThrowIfCancellationRequested();
        using var signal = new AbsoluteDeadlineSignal(deadline, timeProvider);
        if (signal.IsCompleted)
            return false;
        using var registration = signal.ObserveWaitCancellation(cancellationToken);
        await Task.WhenAny(task, signal.Completion).ConfigureAwait(false);

        if (task.IsCompleted)
            return await ClaimTaskCompletionAsync(task, deadline, timeProvider).ConfigureAwait(false);

        // A successful signal means the absolute timer won. On a canceled signal, expiry
        // still wins a tie; otherwise publish the original lifetime token, not a proxy token.
        if (signal.Completion.IsCanceled && !deadline.IsExpired(timeProvider))
            cancellationToken.ThrowIfCancellationRequested();
        return false;
    }
}
