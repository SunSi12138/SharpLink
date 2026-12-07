using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading.Tasks.Sources;

namespace SharpLink.Abstractions;

internal static partial class SharpLinkTimer
{
    // A serial system-clock output pump shares this timer and readiness between
    // MoveNext and sending. The producer keeps its original Task arbitration.
    // The send callback alone consumes its ValueTask and owns the cold physical join.
    internal sealed class GeneratedSourceSendScope(RpcDeadline deadline, CancellationToken token)
        : IDisposable, IValueTaskSource, IThreadPoolWorkItem
    {
        private enum Control : byte { Pending, Expired, Canceled }
        // Readiness has no payload or exception. The original send owns its
        // outcome, and this owner already publishes the continuation itself.
        private const int Published = 1 << 16;
        private int _readiness;
        private Action<object?>? _consumerContinuation;
        private object? _consumerState;
        private ConfiguredValueTaskAwaitable.ConfiguredValueTaskAwaiter _source;
        private ITimer? _timer;
        private CancellationTokenRegistration _registration;
        private TaskCompletionSource? _physicalJoin;
        private Exception? _failure;
        private Action? _sourceContinuation;
        private bool _sourceActive;
        private bool _sourceIsSend;
        private bool _waiting;
        private Control _control;

        internal bool TryStartWait(ValueTask send, out ValueTask readiness)
        {
            readiness = default;
            var source = send.ConfigureAwait(false).GetAwaiter();
            short version;
            lock (this)
            {
                version = BeginUnderGate(sending: true);
                _source = source;
            }

            // Establish the sole physical GetResult before deadline or cancellation can exit
            // this method. OnCompleted for the pre-credit builder does not run user code here.
            if (source.IsCompleted)
                OnSourceCompleted();
            else
                source.UnsafeOnCompleted(_sourceContinuation ??= OnSourceCompleted);

            if (deadline.IsExpired(TimeProvider.System))
                return false;
            lock (this)
            {
                if (!_sourceActive)
                    return true;
            }

            token.ThrowIfCancellationRequested();
            lock (this)
            {
                if (!EnsureTimerUnderGate())
                    return false;
            }

            // A hanging cancellation observer on the send must not suppress the pump's
            // notification: register after the send on each genuinely suspended item.
            _registration = token.UnsafeRegister(
                static state => ((GeneratedSourceSendScope)state!).OnCancellation(), this);
            readiness = new ValueTask(this, version);
            return true;
        }

        internal ValueTask WaitForMoveReadyAsync(Task move)
        {
            if (deadline.IsExpired(TimeProvider.System) || move.IsCompleted)
                return default;
            token.ThrowIfCancellationRequested();
            lock (this)
            {
                if (!EnsureTimerUnderGate())
                    return default;
            }

            // As for sends, register after the current original operation.
            _registration = token.UnsafeRegister(
                static state => ((GeneratedSourceSendScope)state!).OnCancellation(), this);
            lock (this)
            {
                if (move.IsCompleted || _control != Control.Pending)
                    return default;
                var version = BeginUnderGate(sending: false);
                move.ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(_sourceContinuation ??= OnSourceCompleted);
                return new ValueTask(this, version);
            }
        }

        internal bool ClaimMove(Task move)
        {
            // Do not depend on when the Task's notification happened: an
            // already-terminal producer Task precedes later cancellation.
            if (move.IsCompleted)
            {
                if (deadline.IsExpired(TimeProvider.System))
                    return false;
                move.GetAwaiter().GetResult();
                return true;
            }

            Control control;
            lock (this)
                control = _control;
            if (control == Control.Canceled && !deadline.IsExpired(TimeProvider.System))
                token.ThrowIfCancellationRequested();
            return false;
        }

        private short BeginUnderGate(bool sending)
        {
            Debug.Assert(!_waiting && !_sourceActive && _consumerContinuation is null);
            var version = unchecked((short)(_readiness + 1));
            Volatile.Write(ref _readiness, unchecked((ushort)version));
            _sourceIsSend = sending;
            _sourceActive = true;
            _failure = null;
            _waiting = true;
            return version;
        }

        internal bool Claim()
        {
            Exception? failure;
            bool sourceFinished;
            Control control;
            lock (this)
            {
                sourceFinished = !_sourceActive;
                failure = _failure;
                control = _control;
            }

            if (deadline.IsExpired(TimeProvider.System))
                return false;
            if (sourceFinished)
            {
                if (failure is not null)
                    ExceptionDispatchInfo.Throw(failure);
                return true;
            }

            if (control == Control.Canceled)
                token.ThrowIfCancellationRequested();
            return false;
        }

        internal Task? RetainPendingSource()
        {
            lock (this)
                return _sourceActive
                    ? (_physicalJoin ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task
                    : null;
        }

        private void OnSourceCompleted()
        {
            ConfiguredValueTaskAwaitable.ConfiguredValueTaskAwaiter source;
            lock (this)
            {
                if (!_sourceIsSend)
                {
                    _sourceActive = false;
                    // A producer completion must not inline the output pump
                    // on the application's Task completion thread.
                    PublishUnderGate(inline: false);
                    return;
                }
                source = _source;
            }

            Exception? failure = null;
            try { source.GetResult(); }
            catch (Exception exception) { failure = exception; }

            TaskCompletionSource? join;
            Completion ready;
            lock (this)
            {
                _source = default;
                _failure = failure;
                _sourceActive = false;
                join = _physicalJoin;
                _physicalJoin = null;
                ready = PublishUnderGate(inline: failure is null);
            }

            // The actual send, its GetResult, and this owner gate have all exited.
            // The pump can begin its next item inline, with no further owner access here.
            join?.TrySetResult();
            ready.Invoke();
        }

        private bool EnsureTimerUnderGate()
        {
            if (_timer is null)
            {
                _timer = TimeProvider.System.CreateTimer(
                    static state => ((GeneratedSourceSendScope)state!).OnTimer(),
                    this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                ArmTimerUnderGate();
            }
            return _control == Control.Pending;
        }

        private void OnTimer()
        {
            lock (this)
            {
                if (_timer is null || _control != Control.Pending)
                    return;
                ArmTimerUnderGate();
            }
        }

        private void ArmTimerUnderGate()
        {
            var remaining = deadline.GetRemaining(TimeProvider.System);
            if (remaining > TimeSpan.Zero)
            {
                _timer!.Change(remaining > MaximumDelay ? MaximumDelay : remaining, Timeout.InfiniteTimeSpan);
                if (!deadline.IsExpired(TimeProvider.System))
                    return;
            }

            _control = Control.Expired;
            PublishUnderGate(inline: false);
        }

        private void OnCancellation()
        {
            lock (this)
            {
                if (_timer is null || _control != Control.Pending)
                    return;
                _control = Control.Canceled;
                PublishUnderGate(inline: false);
            }
        }

        private Completion PublishUnderGate(bool inline)
        {
            if (!_waiting || (_readiness & Published) != 0)
                return default;
            // Publish status under the gate and detach the continuation before
            // invoking it. The next item may reset the receipt after that handoff.
            Volatile.Write(ref _readiness, _readiness | Published);
            if (inline)
                return DetachUnderGate();
            QueueConsumerUnderGate();
            return default;
        }

        private void QueueConsumerUnderGate()
        {
            if (_consumerContinuation is not null)
                ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: _sourceIsSend);
        }

        private Completion DetachUnderGate()
        {
            var consumer = new Completion(_consumerContinuation, _consumerState);
            _consumerContinuation = null;
            _consumerState = null;
            return consumer;
        }

        private readonly record struct Completion(Action<object?>? Callback, object? State)
        {
            internal void Invoke() => Callback?.Invoke(State);
        }

        void IThreadPoolWorkItem.Execute()
        {
            Completion ready;
            lock (this)
                ready = DetachUnderGate();
            ready.Invoke();
        }

        internal void EndWait()
        {
            lock (this)
                _waiting = false;
            var registration = _registration;
            _registration = default;
            registration.Dispose();
        }

        public void Dispose()
        {
            try { EndWait(); }
            finally
            {
                ITimer? timer;
                lock (this)
                {
                    timer = _timer;
                    _timer = null;
                }
                timer?.Dispose();
            }
        }

        private bool IsPublished(short version)
        {
            var readiness = Volatile.Read(ref _readiness);
            if (unchecked((short)readiness) != version)
                throw new InvalidOperationException("The generated send readiness has been reused.");
            return (readiness & Published) != 0;
        }

        ValueTaskSourceStatus IValueTaskSource.GetStatus(short version)
            => IsPublished(version) ? ValueTaskSourceStatus.Succeeded : ValueTaskSourceStatus.Pending;

        void IValueTaskSource.OnCompleted(Action<object?> continuation, object? state, short version,
            ValueTaskSourceOnCompletedFlags flags)
        {
            // The only consumer awaits ConfigureAwait(false), using its own
            // async state-machine execution context.
            Debug.Assert(flags == ValueTaskSourceOnCompletedFlags.None);
            lock (this)
            {
                var published = IsPublished(version);
                Debug.Assert(_consumerContinuation is null);
                _consumerContinuation = continuation;
                _consumerState = state;
                // Do not reenter an awaiter that is still installing its
                // continuation when the original completion arrived early.
                if (published)
                    QueueConsumerUnderGate();
            }
        }

        void IValueTaskSource.GetResult(short version)
        {
            if (!IsPublished(version))
                throw new InvalidOperationException("The generated send has not published readiness.");
        }
    }
}
