namespace SharpLink.Abstractions;

internal static partial class SharpLinkTimer
{
    // The pump awaits readiness itself; the original Task is still the physical send.
    // Keep per-send registration on the lazy system signal, not in the pump's state machine.
    internal struct GeneratedSendDeadlineScope : IDisposable
    {
        private GeneratedSendDeadlineSignal? _systemSignal;

        internal bool TryStartWait(
            Task task, RpcDeadline deadline, CancellationToken cancellationToken, out ValueTask readiness)
        {
            readiness = default;
            if (deadline.IsExpired(TimeProvider.System))
                return false;
            if (task.IsCompleted)
                return true;

            cancellationToken.ThrowIfCancellationRequested();
            var signal = _systemSignal ??= new GeneratedSendDeadlineSignal(deadline);
            if (signal.IsCompleted)
                return false;

            // Register after the physical send so its cancellation observers cannot
            // hold up this logical notification while callbacks unwind in LIFO order.
            signal.ObserveSendCancellation(cancellationToken);
            readiness = new ValueTask(Task.WhenAny(task, signal.Completion));
            return true;
        }

        internal bool Claim(Task task, RpcDeadline deadline, CancellationToken cancellationToken)
            => ClaimTaskAfterDeadlineSignal(task, deadline, TimeProvider.System,
                cancellationToken, _systemSignal?.Completion);

        internal void EndWait() => _systemSignal?.EndWait();

        public void Dispose()
        {
            var signal = _systemSignal;
            _systemSignal = null;
            if (signal is null)
                return;
            try { signal.EndWait(); }
            finally { signal.Dispose(); }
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
        return ClaimTaskAfterDeadlineSignal(task, deadline, timeProvider, cancellationToken, signal.Completion);
    }

    // A pending intercepted MoveNext already has one physical Task. Use a single
    // one-shot signal for the deadline and caller cancellation; the iterator owns
    // the original Task and its late observation.
    internal static async ValueTask<bool> WaitForSystemStreamMoveAsync(
        Task task, RpcDeadline deadline, CancellationToken cancellationToken)
    {
        if (deadline.IsExpired(TimeProvider.System))
            return false;
        if (task.IsCompleted)
            return ClaimTaskAfterDeadlineSignal(task, deadline, TimeProvider.System, cancellationToken, signal: null);

        cancellationToken.ThrowIfCancellationRequested();
        using var signal = new InlineCancellationDeadlineSignal(deadline);
        if (signal.IsCompleted)
            return false;
        using var registration = signal.ObserveWaitCancellation(cancellationToken);
        await Task.WhenAny(task, signal.Completion).ConfigureAwait(false);
        return ClaimTaskAfterDeadlineSignal(task, deadline, TimeProvider.System, cancellationToken, signal.Completion);
    }

    // The old Task.WaitAsync proxy could resume inline during Cancel, before
    // earlier lifetime callbacks unwind. Keep that handoff for the client
    // output iterator, without invoking it inline from the timer callback.
    private sealed class InlineCancellationDeadlineSignal(RpcDeadline deadline)
        : AbsoluteDeadlineSignal(deadline, TimeProvider.System, TaskCreationOptions.None)
    {
        protected override void CompleteFromTimer()
            => ThreadPool.UnsafeQueueUserWorkItem(static signal => signal.CompleteDeadline(), this, preferLocal: false);
    }

    private static bool ClaimTaskAfterDeadlineSignal(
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
