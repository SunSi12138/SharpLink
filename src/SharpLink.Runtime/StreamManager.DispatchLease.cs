namespace SharpLink.Runtime;

internal sealed partial class StreamManager
{
    // A direct stream starts active. A deferred input is itself the entry and
    // remains the same object through activation, EOF, late credit and removal.
    // Neither kind of entry can be recycled into a different route generation.
    private class DirectEntry(IStreamDispatcher dispatcher) : DispatcherEntry(dispatcher), IStreamDispatchState { }

    internal abstract class DispatcherEntry
    {
        private const int ClosedMask = int.MinValue;
        private const int CountMask = int.MaxValue;
        private int _state;

        // Independent, monotonic signals. Never overwrite a concurrent terminal
        // or detach notification, and leave the full dispatch count available.
        private const int PeerTerminal = 1;
        private const int ReceiveTerminalPublished = 2;
        private const int Detached = 4;
        private const int DrainedNotified = 8;
        private const int CancellationClaimed = 16;
        private const int LateAbandonmentAllowed = 32;
        private int _signals;

        // Lazily shares the distinct drain/detach completions without growing common entries.
        private DispatcherEntryCompletions? _completions;

        protected DispatcherEntry() => Dispatcher = (IStreamDispatcher)this;

        protected DispatcherEntry(IStreamDispatcher dispatcher)
            => Dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));

        internal IStreamDispatcher Dispatcher { get; }

        internal virtual bool IsSecondInput => false;
        internal virtual DispatcherEntry? First
        {
            get => null;
            set => throw new InvalidOperationException("Only the second input holds a sibling.");
        }

        public bool HasActiveDispatches => (Volatile.Read(ref _state) & CountMask) != 0;

        public bool IsDetached => (Volatile.Read(ref _signals) & Detached) != 0;

        internal bool PeerTerminalReceived => (Volatile.Read(ref _signals) & PeerTerminal) != 0;

        internal bool MarkPeerTerminalReceived()
            => (Interlocked.Or(ref _signals, PeerTerminal) & PeerTerminal) == 0;

        internal bool HasOtherDispatches => (Volatile.Read(ref _state) & CountMask) > 1;

        // The caller still owns one lookup. Its release or a later release
        // will see the callback, even if the other ingress has just finished.
        internal void DeferPeerTerminal(Action publish)
            => GetOrCreateCompletions().SetPendingPeerTerminal(publish);

        public bool TryClaimCancellation()
            => (Interlocked.Or(ref _signals, CancellationClaimed) & CancellationClaimed) == 0;

        public void AllowLateAbandonment() => Interlocked.Or(ref _signals, LateAbandonmentAllowed);

        public bool TryClaimLateAbandonment()
            => (Dispatcher is not IStreamLocalAbortDispatcher ||
                (Volatile.Read(ref _signals) & LateAbandonmentAllowed) != 0) && TryClaimCancellation();

        internal bool TryPublishReceiveTerminal()
            => (Interlocked.Or(ref _signals, ReceiveTerminalPublished) & ReceiveTerminalPublished) == 0;

        internal bool TryAcquire()
        {
            while (true)
            {
                var state = Volatile.Read(ref _state);
                if ((state & ClosedMask) != 0 || (state & CountMask) == CountMask)
                    return false;
                if (Interlocked.CompareExchange(ref _state, state + 1, state) != state)
                    continue;

                return true;
            }
        }

        internal void Release()
        {
            var state = Interlocked.Decrement(ref _state);
            if ((state & CountMask) == CountMask)
                throw new InvalidOperationException("Stream dispatcher lease underflowed.");
            if (state == 0)
                Volatile.Read(ref _completions)?.PublishPendingPeerTerminal(this);
            else if (state == ClosedMask)
                FinishLastDispatch();
        }

        private void FinishLastDispatch()
        {
            var signaled = false;
            try
            {
                Volatile.Read(ref _completions)?.SignalClosedAndDrained();
                signaled = true;
            }
            finally
            {
                if (IsDetached)
                {
                    // A deferred terminal can fault. Still release the lease once,
                    // preserving the terminal fault if the lease callback also fails.
                    try { NotifyDrainedOnce(); }
                    catch (Exception) when (!signaled) { }
                }
            }
        }

        public ValueTask WaitForDispatchesDrainedAsync()
        {
            if (!HasActiveDispatches)
                return ValueTask.CompletedTask;

            var completions = GetOrCreateCompletions();
            if (!HasActiveDispatches)
            {
                completions.SignalDispatchesDrained();
                return ValueTask.CompletedTask;
            }

            return completions.WaitForDispatchesDrainedAsync();
        }

        public void AfterDispatchesDrained(Action action)
        {
            var completions = GetOrCreateCompletions();
            completions.SetAfterDispatchesDrained(action);
            if (!HasActiveDispatches)
                completions.SignalDispatchesDrained();
        }

        public ValueTask WaitForDetachedAsync(CancellationToken cancellationToken)
        {
            if (IsDetached)
                return ValueTask.CompletedTask;

            var completions = GetOrCreateCompletions();
            if (IsDetached)
            {
                completions.SignalDetached();
                return ValueTask.CompletedTask;
            }

            return completions.WaitForDetachedAsync(cancellationToken);
        }

        public void Close()
        {
            while (true)
            {
                var state = Volatile.Read(ref _state);
                if ((state & ClosedMask) != 0)
                    return;
                if (Interlocked.CompareExchange(ref _state, state | ClosedMask, state) == state)
                    return;
            }
        }

        internal void Detach()
        {
            Close();
            if ((Interlocked.Or(ref _signals, Detached) & Detached) != 0)
                return;
            Volatile.Read(ref _completions)?.SignalDetached();
            if (!HasActiveDispatches)
                NotifyDrainedOnce();
        }

        private void NotifyDrainedOnce()
        {
            // Detach and the last Release can both see a closed, idle entry. Only
            // one may notify the dispatcher, which could be rented again immediately.
            if ((Interlocked.Or(ref _signals, DrainedNotified) & DrainedNotified) != 0)
                return;
            if (this is PreAdmissionStreamDispatcher stream)
                stream.OnRouteDrained();
            else if (Dispatcher is IStreamDispatchLease lease)
                lease.OnDispatchesDrained();
        }

        private DispatcherEntryCompletions GetOrCreateCompletions()
        {
            var completions = Volatile.Read(ref _completions);
            if (completions is not null)
                return completions;

            var created = new DispatcherEntryCompletions();
            return Interlocked.CompareExchange(ref _completions, created, null) ?? created;
        }

        private sealed class DispatcherEntryCompletions
        {
            private int _dispatchesDrainedSignaled;
            private int _detachedSignaled;
            private Action? _afterDispatchesDrained;
            private Action? _pendingPeerTerminal;
            private TaskCompletionSource? _dispatchesDrainedCompletion;
            private TaskCompletionSource? _detachedCompletion;

            internal void SetPendingPeerTerminal(Action publish)
                => Volatile.Write(ref _pendingPeerTerminal, publish);

            internal void PublishPendingPeerTerminal(DispatcherEntry entry)
            {
                // A release that observed zero before the callback was installed
                // can resume late. Confirm idle *after* observing the callback.
                if (Volatile.Read(ref _pendingPeerTerminal) is not null && !entry.HasActiveDispatches)
                    Interlocked.Exchange(ref _pendingPeerTerminal, null)?.Invoke();
            }

            internal void SignalClosedAndDrained()
            {
                // A concurrent local removal took responsibility for this route.
                Volatile.Write(ref _pendingPeerTerminal, null);
                SignalDispatchesDrained();
            }

            internal void SignalDispatchesDrained()
            {
                if (Interlocked.Exchange(ref _dispatchesDrainedSignaled, 1) == 0)
                    Volatile.Read(ref _dispatchesDrainedCompletion)?.TrySetResult();
                Interlocked.Exchange(ref _afterDispatchesDrained, null)?.Invoke();
            }

            internal void SetAfterDispatchesDrained(Action action)
            {
                Volatile.Write(ref _afterDispatchesDrained, action);
                if (Volatile.Read(ref _dispatchesDrainedSignaled) != 0)
                    Interlocked.Exchange(ref _afterDispatchesDrained, null)?.Invoke();
            }

            internal void SignalDetached()
            {
                if (Interlocked.Exchange(ref _detachedSignaled, 1) == 0)
                    Volatile.Read(ref _detachedCompletion)?.TrySetResult();
            }

            internal ValueTask WaitForDispatchesDrainedAsync()
            {
                if (Volatile.Read(ref _dispatchesDrainedSignaled) != 0)
                    return ValueTask.CompletedTask;

                var completion = GetOrCreateCompletion(ref _dispatchesDrainedCompletion);
                if (Volatile.Read(ref _dispatchesDrainedSignaled) != 0)
                    completion.TrySetResult();
                return new ValueTask(completion.Task);
            }

            internal ValueTask WaitForDetachedAsync(CancellationToken cancellationToken)
            {
                if (Volatile.Read(ref _detachedSignaled) != 0)
                    return ValueTask.CompletedTask;

                var completion = GetOrCreateCompletion(ref _detachedCompletion);
                if (Volatile.Read(ref _detachedSignaled) != 0)
                    completion.TrySetResult();
                return cancellationToken.CanBeCanceled
                    ? new ValueTask(completion.Task.WaitAsync(cancellationToken))
                    : new ValueTask(completion.Task);
            }

            private static TaskCompletionSource GetOrCreateCompletion(
                ref TaskCompletionSource? completion)
            {
                var existing = Volatile.Read(ref completion);
                if (existing is not null)
                    return existing;

                var created = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                return Interlocked.CompareExchange(ref completion, created, null) ?? created;
            }
        }
    }
}
