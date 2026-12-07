namespace SharpLink.Abstractions;

internal static partial class SharpLinkTimer
{
    // A pump never needs both system-clock owner kinds; keep one reference in the pump's
    // state machine. Default, untimed and custom-clock calls do not allocate an owner.
    internal struct GeneratedSendDeadlineScope : IDisposable
    {
        private object? _owner;

        internal bool TryStartWait(
            Task task, RpcDeadline deadline, CancellationToken cancellationToken, out ValueTask readiness)
        {
            readiness = default;
            if (deadline.IsExpired(TimeProvider.System))
                return false;
            if (task.IsCompleted)
                return true;

            cancellationToken.ThrowIfCancellationRequested();
            var signal = (GeneratedSendDeadlineSignal)(_owner ??= new GeneratedSendDeadlineSignal(deadline));
            if (signal.IsCompleted)
                return false;

            // Register after the physical send so its cancellation observers cannot
            // hold up this logical notification while callbacks unwind in LIFO order.
            signal.ObserveSendCancellation(cancellationToken);
            readiness = new ValueTask(Task.WhenAny(task, signal.Completion));
            return true;
        }

        internal bool TryStartWait(
            ValueTask source, RpcDeadline deadline, CancellationToken cancellationToken, out ValueTask readiness)
            => ((GeneratedSourceSendScope)(_owner ??= new GeneratedSourceSendScope(deadline, cancellationToken)))
                .TryStartWait(source, out readiness);

        internal ValueTask WaitForMoveReadyAsync(
            Task source, RpcDeadline deadline, CancellationToken cancellationToken)
            => ((GeneratedSourceSendScope)(_owner ??= new GeneratedSourceSendScope(deadline, cancellationToken)))
                .WaitForMoveReadyAsync(source);

        internal bool ClaimMove(Task source) => ((GeneratedSourceSendScope)_owner!).ClaimMove(source);

        // A null Task represents a send whose physical receipt was not materialized.
        internal bool Claim(Task? task, RpcDeadline deadline, CancellationToken cancellationToken)
            => task is null
                ? ((GeneratedSourceSendScope)_owner!).Claim()
                : ClaimGeneratedSendCompletion(task, deadline, TimeProvider.System,
                    cancellationToken, (_owner as GeneratedSendDeadlineSignal)?.Completion);

        internal Task? RetainPendingSource() => (_owner as GeneratedSourceSendScope)?.RetainPendingSource();

        internal void EndWait()
        {
            if (_owner is GeneratedSourceSendScope direct)
                direct.EndWait();
            else
                (_owner as GeneratedSendDeadlineSignal)?.EndWait();
        }

        public void Dispose()
        {
            var owner = _owner;
            _owner = null;
            if (owner is GeneratedSourceSendScope direct)
            {
                direct.Dispose();
                return;
            }
            if (owner is GeneratedSendDeadlineSignal signal)
            {
                try { signal.EndWait(); }
                finally { signal.Dispose(); }
            }
        }
    }

    private sealed class GeneratedSendDeadlineSignal(RpcDeadline deadline)
        : AbsoluteDeadlineSignal(deadline, TimeProvider.System)
    {
        private CancellationTokenRegistration _registration;

        internal void ObserveSendCancellation(CancellationToken cancellationToken)
            => _registration = ObserveWaitCancellation(cancellationToken);

        internal void EndWait()
        {
            var registration = _registration;
            _registration = default;
            registration.Dispose();
        }
    }

    // Preserve a one-shot timer and the existing arm/dispose behavior for custom clocks.
    internal static ValueTask<bool> WaitForCustomGeneratedSendAsync(
        Task task, RpcDeadline deadline, TimeProvider timeProvider, CancellationToken cancellationToken)
    {
        if (deadline.IsExpired(timeProvider))
            return new(false);
        if (task.IsCompleted)
            return ClaimTaskCompletionAsync(task, deadline, timeProvider);

        cancellationToken.ThrowIfCancellationRequested();
        return WaitForSendSignalAsync(task, deadline, timeProvider, cancellationToken);
    }

    private static async ValueTask<bool> WaitForSendSignalAsync(
        Task task, RpcDeadline deadline, TimeProvider timeProvider, CancellationToken cancellationToken)
    {
        using var signal = new AbsoluteDeadlineSignal(deadline, timeProvider);
        if (signal.IsCompleted)
            return false;
        using var registration = signal.ObserveWaitCancellation(cancellationToken);
        await Task.WhenAny(task, signal.Completion).ConfigureAwait(false);
        return ClaimGeneratedSendCompletion(task, deadline, timeProvider, cancellationToken, signal.Completion);
    }

    private static bool ClaimGeneratedSendCompletion(
        Task task, RpcDeadline deadline, TimeProvider timeProvider, CancellationToken cancellationToken, Task? signal)
    {
        if (task.IsCompleted)
        {
            if (deadline.IsExpired(timeProvider))
                return false;
            task.GetAwaiter().GetResult();
            return true;
        }

        // A successful signal means the absolute timer won. On a canceled signal, expiry
        // still wins a tie; otherwise publish the original lifetime token, not a proxy token.
        if (signal?.IsCanceled == true && !deadline.IsExpired(timeProvider))
            cancellationToken.ThrowIfCancellationRequested();
        return false;
    }
}
