using System.Threading.Tasks.Sources;

namespace SharpLink;

internal interface IQueuedAttempt
{
    void Withdraw();
}

public sealed partial class PeerSession
{
    // Admission, withdrawal and disconnect classification have one linearization
    // point for every call shape. Only the writer assigns IDs under _send.
    private abstract class WireCall : IRequestSubmission, IRequestProgress, IQueuedAttempt
    {
        protected readonly PeerSession _session;
        protected readonly byte _origin;
        protected long _id;
        protected bool _outgoing => _origin == _session._origin;
        private int _submission; // 0 queued, 1 submitted, 2 withdrawn
        // Published by the writer before the physical request receipt that
        // FinishAsync always joins. Fixed and withdrawn attempts have no lease.
        internal TargetLease Target;
        internal DeadlineCancellation? LogicalBudget;

        protected WireCall(PeerSession session, byte origin, long id)
            => (_session, _origin, _id) = (session, origin, id);

        internal long Id => _id;
        internal CancellationToken Token { get; init; }
        internal abstract DeadlineCancellation Cancellation { get; }
        internal bool TimedOut => Cancellation.TimedOut;
        internal bool Submitted => Volatile.Read(ref _submission) == 1;

        bool IRequestProgress.Submitted => Submitted;
        bool IRequestProgress.Flushed => FlushedSuccessfully;
        internal abstract bool FlushedSuccessfully { get; }

        bool IRequestSubmission.Withdrawn => Volatile.Read(ref _submission) == 2;
        void IRequestSubmission.TightenDeadline(ref RpcDeadline deadline)
            => Cancellation.ArmEarlier(ref deadline, _session._node.Clock);
        bool IRequestSubmission.TrySubmit()
        {
            // Under the send and eligibility locks only read published state
            // and claim the queue entry. Never signal callbacks here.
            if (LogicalBudget is { CancellationPending: true })
            {
                WithdrawIfQueued();
                return false;
            }
            return !Token.IsCancellationRequested && Interlocked.CompareExchange(ref _submission, 1, 0) == 0;
        }
        void IRequestSubmission.WriteFailed(Exception error) => WriteFailed(error);
        protected int WithdrawIfQueued() => Interlocked.CompareExchange(ref _submission, 2, 0);
        void IQueuedAttempt.Withdraw()
        {
            // Leave a submitted call to the regular first-terminal path.
            if (WithdrawIfQueued() == 0) Cancellation.SignalCaller();
        }

        internal RpcDeliveryException Disconnected(Exception? cause = null) => new(WithdrawIfQueued() == 1, cause);
        internal void Cancel() => Cancellation.Stop();

        // Once a scalar response owns the slot, keeping its compressed bytes
        // may wait for the decoder budget lock. Fence the session's close
        // registration before the claim, not after that wait.
        protected bool ScalarReplyCancelled()
            => _session._compression == null ? Token.IsCancellationRequested : !Cancellation.TryProtectScalarReply();

        internal virtual void AssignId(long id)
        {
            if (!_outgoing || _id != 0 || id <= 0) throw new InvalidOperationException();
            _id = id;
        }

        internal abstract IWriteCompletion Receipt { get; }
        internal abstract Task RequestFlush { get; }
        internal abstract Exception? Failure { get; }
        internal abstract void WriteFailed(Exception error);
        internal abstract void Fail(Exception error);
        internal abstract void Complete(ReceivedReply result);
        internal abstract void Receive(PeerFrame frame);
        internal abstract void Finish();
    }

    // An outbound unary attempt has one logical waiter. Never reuse this
    // instance: a GoAway snapshot, cancellation callback or physical receipt
    // can still refer to it after a retry has started.
    private sealed class UnaryCall : WireCall, ICallCancellationObserver, IWriteCompletion,
        IValueTaskSource<ReceivedReply>
    {
        private ManualResetValueTaskSourceCore<ReceivedReply> _reply = new() { RunContinuationsAsynchronously = true };
        private PeerWriter.RequestReceipt _receipt;
        private int _terminal;
        private Exception? _failure;

        internal UnaryCall(PeerSession session, TimeSpan remaining, CancellationToken token)
            : base(session, session._origin, 0)
        {
            Cancellation = new(remaining, session._node.Clock, token, session._closed.Token, observer: this);
            Token = Cancellation.Token;
        }

        internal override DeadlineCancellation Cancellation { get; }
        internal override IWriteCompletion Receipt => this;
        internal override Task RequestFlush => _receipt.RequestFlush;
        internal override bool FlushedSuccessfully => _receipt.FlushedSuccessfully;
        void IWriteCompletion.Flushed(Exception? error) => _receipt.Flushed(error);

        internal override Exception? Failure => _failure;
        private bool TryClaim() => Interlocked.CompareExchange(ref _terminal, 1, 0) == 0;
        internal override void WriteFailed(Exception error)
        {
            if (!TryClaim()) return;
            _failure = error;
            _reply.SetException(error);
        }

        internal override void Fail(Exception error)
        {
            WriteFailed(error);
            Cancellation.StopFromPeer();
        }

        void ICallCancellationObserver.OnCancellation(DeadlineCancellation reason) => CancelReply(reason);

        private void CancelReply(DeadlineCancellation reason)
        {
            // Registration can fire synchronously during construction. Use
            // the supplied reason before Cancellation and Token are assigned.
            if (Volatile.Read(ref _terminal) != 0) return;
            WithdrawIfQueued();
            if (!TryClaim()) return;
            Exception error;
            if (reason.TimedOut) error = Deadline();
            else if (reason.CallerCancellation is { IsCancellationRequested: true } caller)
                error = new TaskCanceledException(null, null, caller);
            else if (_session._closed.IsCancellationRequested) error = Disconnected();
            else error = new TaskCanceledException(null, null, reason.Token);
            // Publish the selected cause before resuming the reply waiter.
            // A later disconnect or caller cancellation cannot reclassify it.
            _failure = error;
            _reply.SetException(error);
        }

        internal override void Complete(ReceivedReply result)
        {
            if (ScalarReplyCancelled())
            {
                CancelReply(Cancellation);
                return;
            }
            if (!TryClaim()) return;
            // The reader still owns the original reference. Only the winning
            // reply transfers a second one to the single InvokeAsync waiter.
            _reply.SetResult(_session.RetainReply(result));
        }

        internal override void Receive(PeerFrame frame) => throw PeerFrame.Protocol();

        internal override void Finish()
        {
            Cancel();
            Cancellation.Dispose();
        }

        internal ValueTask<ReceivedReply> Reply => new(this, _reply.Version);
        ReceivedReply IValueTaskSource<ReceivedReply>.GetResult(short token)
        {
            // Drop both the consumed payload and the pooled awaiter's box
            // even if a delayed flush retains this attempt. The terminal
            // claim is permanent and no second waiter is ever issued.
            try { return _reply.GetResult(token); }
            finally { _reply.Reset(); }
        }
        ValueTaskSourceStatus IValueTaskSource<ReceivedReply>.GetStatus(short token) => _reply.GetStatus(token);
        void IValueTaskSource<ReceivedReply>.OnCompleted(Action<object?> continuation, object? state, short token,
            ValueTaskSourceOnCompletedFlags flags) => _reply.OnCompleted(continuation, state, token, flags);
    }
}
