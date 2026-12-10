using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading.Tasks.Sources;

namespace SharpLink.Abstractions;

internal static partial class SharpLinkTimer
{
    // A serial system-clock output pump consumes readiness; the callback alone consumes the
    // original send. A Task is needed only to join an unfinished send after logical exit.
    internal sealed class GeneratedSourceSendScope(RpcDeadline deadline, CancellationToken token)
        : IDisposable, IValueTaskSource
    {
        private enum Control : byte { Pending, Expired, Canceled }
        private ManualResetValueTaskSourceCore<bool> _readiness;
        private Action<object?>? _consumerContinuation;
        private object? _consumerState;
        private ConfiguredValueTaskAwaitable.ConfiguredValueTaskAwaiter _source;
        private ITimer? _timer;
        private CancellationTokenRegistration _registration;
        private TaskCompletionSource? _physicalJoin;
        private Exception? _failure;
        private Action? _sourceContinuation;
        private bool _sourceActive;
        private bool _waiting;
        private bool _ready;
        private Control _control;

        internal bool TryStartWait(ValueTask send, out ValueTask readiness)
        {
            readiness = default;
            var source = send.ConfigureAwait(false).GetAwaiter();
            lock (this)
            {
                Debug.Assert(!_waiting && !_sourceActive && _consumerContinuation is null);
                _readiness.Reset();
                _source = source;
                _sourceActive = true;
                _failure = null;
                _waiting = true;
                _ready = false;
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
                if (_timer is null)
                {
                    _timer = TimeProvider.System.CreateTimer(
                        static state => ((GeneratedSourceSendScope)state!).OnTimer(),
                        this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                    ArmTimerUnderGate();
                }
                if (_control != Control.Pending)
                    return false;
            }

            // A hanging cancellation observer on the send must not suppress the pump's
            // notification: register after the send on each genuinely suspended item.
            _registration = token.UnsafeRegister(
                static state => ((GeneratedSourceSendScope)state!).OnCancellation(), this);
            readiness = new ValueTask(this, _readiness.Version);
            return true;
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
                source = _source;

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
                ready = PublishUnderGate();
            }

            // The actual send, its GetResult, and this owner gate have all exited.
            // The pump can begin its next item inline, with no further owner access here.
            join?.TrySetResult();
            if (failure is null)
                ready.Invoke();
            else
                ready.Schedule();
        }

        private void OnTimer()
        {
            Completion ready;
            lock (this)
            {
                if (_timer is null || _control != Control.Pending)
                    return;
                ready = ArmTimerUnderGate();
            }
            ready.Schedule();
        }

        private Completion ArmTimerUnderGate()
        {
            var remaining = deadline.GetRemaining(TimeProvider.System);
            if (remaining > TimeSpan.Zero)
            {
                _timer!.Change(remaining > MaximumDelay ? MaximumDelay : remaining, Timeout.InfiniteTimeSpan);
                if (!deadline.IsExpired(TimeProvider.System))
                    return default;
            }

            _control = Control.Expired;
            return PublishUnderGate();
        }

        private void OnCancellation()
        {
            Completion ready;
            lock (this)
            {
                if (_timer is null || _control != Control.Pending)
                    return;
                _control = Control.Canceled;
                ready = PublishUnderGate();
            }
            ready.Schedule();
        }

        private Completion PublishUnderGate()
        {
            if (!_waiting || _ready)
                return default;
            _ready = true;
            // The core stores the version/status only. Never invoke a consumer
            // or let it reset the next receipt while this gate is still held.
            _readiness.SetResult(true);
            var consumer = new Completion(_consumerContinuation, _consumerState);
            _consumerContinuation = null;
            _consumerState = null;
            return consumer;
        }

        private readonly record struct Completion(Action<object?>? Callback, object? State)
        {
            internal void Invoke() => Callback?.Invoke(State);

            internal void Schedule()
            {
                if (Callback is not null)
                    ThreadPool.UnsafeQueueUserWorkItem(Callback, State, preferLocal: true);
            }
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

        ValueTaskSourceStatus IValueTaskSource.GetStatus(short version) => _readiness.GetStatus(version);

        void IValueTaskSource.OnCompleted(Action<object?> continuation, object? state, short version,
            ValueTaskSourceOnCompletedFlags flags)
        {
            // The only consumer awaits ConfigureAwait(false), using its own
            // async state-machine execution context.
            Debug.Assert(flags == ValueTaskSourceOnCompletedFlags.None);
            lock (this)
            {
                if (_readiness.GetStatus(version) == ValueTaskSourceStatus.Pending)
                {
                    Debug.Assert(_consumerContinuation is null);
                    _consumerContinuation = continuation;
                    _consumerState = state;
                    return;
                }
            }
            // When readiness preceded registration, do not reenter the awaiter
            // inline before it has finished installing the continuation.
            new Completion(continuation, state).Schedule();
        }

        void IValueTaskSource.GetResult(short version) => _ = _readiness.GetResult(version);
    }
}
