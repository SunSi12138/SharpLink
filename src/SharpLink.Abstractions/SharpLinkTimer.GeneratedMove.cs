namespace SharpLink.Abstractions;

internal static partial class SharpLinkTimer
{
    // A single output pump owns this scope for its serial sends, all of which share
    // one absolute deadline. Custom clocks retain a fresh timer per pending send.
    internal struct GeneratedSendDeadlineScope : IDisposable
    {
        private AbsoluteDeadlineSignal? _systemSignal;

        internal ValueTask<bool> WaitAsync(
            Task task, RpcDeadline deadline, TimeProvider timeProvider, CancellationToken cancellationToken)
        {
            if (deadline.IsExpired(timeProvider))
                return new(false);
            if (task.IsCompleted)
                return ClaimTaskCompletionAsync(task, deadline, timeProvider);

            cancellationToken.ThrowIfCancellationRequested();
            var sharedSignal = ReferenceEquals(timeProvider, TimeProvider.System)
                ? _systemSignal ??= new AbsoluteDeadlineSignal(deadline, timeProvider)
                : null;
            return WaitForSendSignalAsync(task, deadline, timeProvider, cancellationToken, sharedSignal);
        }

        public void Dispose()
        {
            _systemSignal?.Dispose();
            _systemSignal = null;
        }
    }

    private static async ValueTask<bool> WaitForSendSignalAsync(
        Task task, RpcDeadline deadline, TimeProvider timeProvider, CancellationToken cancellationToken,
        AbsoluteDeadlineSignal? sharedSignal)
    {
        using var ownedSignal = sharedSignal is null ? new AbsoluteDeadlineSignal(deadline, timeProvider) : null;
        var signal = sharedSignal ?? ownedSignal!;
        if (signal.IsCompleted)
            return false;
        // Register after the send so that a new send's own cancellation callback
        // cannot hold up this notification. Task.WhenAny does not own the send.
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
