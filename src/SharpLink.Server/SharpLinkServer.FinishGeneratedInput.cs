using System.Runtime.CompilerServices;
using System.Threading.Tasks.Sources;

namespace SharpLink.Server;

internal sealed partial class SharpLinkServer
{
    private static ValueTask FinishGeneratedInputInvocationAsync(
        ValueTask invocation, ServerGeneratedBridge inputOwner, long requestId)
    {
        if (invocation.IsCompletedSuccessfully)
            return inputOwner.FinishGeneratedInputsAsync(requestId);
        return FinishGeneratedInputObserver.Attach(invocation, inputOwner, requestId);
    }

    // Cross-thread bounded pooled observer that guarantees FinishGeneratedInputsAsync
    // runs after handler completion while avoiding an extra ExceptionDispatchInfo.Throw
    // hop on abnormal stream cancellation/deadline terminals.
    private sealed class FinishGeneratedInputObserver : IValueTaskSource
    {
        private const int PoolCapacity = 32;
        private static readonly FinishGeneratedInputObserver?[] Pool =
            new FinishGeneratedInputObserver?[PoolCapacity];

        private readonly Action _onInvocationCompleted;
        private readonly Action _onCleanupCompleted;
        private ManualResetValueTaskSourceCore<bool> _core;
        private ConfiguredValueTaskAwaitable.ConfiguredValueTaskAwaiter _invocationAwaiter;
        private ConfiguredValueTaskAwaitable.ConfiguredValueTaskAwaiter _cleanupAwaiter;
        private ServerGeneratedBridge? _inputOwner;
        private long _requestId;
        private Exception? _failure;

        private FinishGeneratedInputObserver()
        {
            _onInvocationCompleted = OnInvocationCompleted;
            _onCleanupCompleted = OnCleanupCompleted;
        }

        internal static ValueTask Attach(
            ValueTask invocation, ServerGeneratedBridge inputOwner, long requestId)
        {
            var observer = Rent();
            var version = observer._core.Version;
            var awaiter = invocation.ConfigureAwait(false).GetAwaiter();
            observer._invocationAwaiter = awaiter;
            observer._inputOwner = inputOwner;
            observer._requestId = requestId;
            observer._failure = null;
            if (awaiter.IsCompleted)
                observer.OnInvocationCompleted();
            else
                awaiter.UnsafeOnCompleted(observer._onInvocationCompleted);
            return new ValueTask(observer, version);
        }

        private void OnInvocationCompleted()
        {
            var awaiter = _invocationAwaiter;
            var inputOwner = _inputOwner!;
            var requestId = _requestId;
            _invocationAwaiter = default;
            _inputOwner = null;
            _requestId = 0;

            Exception? failure = null;
            try { awaiter.GetResult(); }
            catch (Exception exception) { failure = exception; }

            ValueTask cleanup;
            try
            {
                cleanup = inputOwner.FinishGeneratedInputsAsync(requestId);
            }
            catch (Exception cleanupException)
            {
                _core.SetException(CombineTerminalExceptions(failure, cleanupException));
                return;
            }

            if (cleanup.IsCompleted)
            {
                try { cleanup.GetAwaiter().GetResult(); }
                catch (Exception cleanupException) { failure = CombineTerminalExceptions(failure, cleanupException); }
                Complete(failure);
                return;
            }

            _failure = failure;
            var cleanupAwaiter = cleanup.ConfigureAwait(false).GetAwaiter();
            _cleanupAwaiter = cleanupAwaiter;
            cleanupAwaiter.UnsafeOnCompleted(_onCleanupCompleted);
        }

        private void OnCleanupCompleted()
        {
            var cleanupAwaiter = _cleanupAwaiter;
            var failure = _failure;
            _cleanupAwaiter = default;
            _failure = null;

            try { cleanupAwaiter.GetResult(); }
            catch (Exception cleanupException) { failure = CombineTerminalExceptions(failure, cleanupException); }
            Complete(failure);
        }

        private void Complete(Exception? failure)
        {
            if (failure is not null)
                _core.SetException(failure);
            else
                _core.SetResult(true);
        }

        public void GetResult(short token)
        {
            try { _ = _core.GetResult(token); }
            finally
            {
                _core.Reset();
                Return(this);
            }
        }

        public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
            => _core.OnCompleted(continuation, state, token, flags);

        private static FinishGeneratedInputObserver Rent()
        {
            var home = Environment.CurrentManagedThreadId & (PoolCapacity - 1);
            for (var offset = 0; offset < PoolCapacity; offset++)
            {
                ref var slot = ref Pool[(home + offset) & (PoolCapacity - 1)];
                var candidate = Volatile.Read(ref slot);
                if (candidate is not null &&
                    ReferenceEquals(Interlocked.CompareExchange(ref slot, null, candidate), candidate))
                    return candidate;
            }
            return new FinishGeneratedInputObserver();
        }

        private static void Return(FinishGeneratedInputObserver observer)
        {
            var home = Environment.CurrentManagedThreadId & (PoolCapacity - 1);
            for (var offset = 0; offset < PoolCapacity; offset++)
            {
                ref var slot = ref Pool[(home + offset) & (PoolCapacity - 1)];
                if (Volatile.Read(ref slot) is null &&
                    Interlocked.CompareExchange(ref slot, observer, null) is null)
                    return;
            }
        }
    }
}
