namespace SharpLink.Runtime;

internal sealed partial class RpcSession
{
    private sealed partial class SendPump
    {
        // One caller (RunAsync), one outstanding batch. Never share this slot with
        // another pump or with an inline reentrant flush while publication unwinds.
        private sealed class NamedPipeFlush : IAsyncStateMachine, IValueTaskSource
        {
            private readonly SendPump _pump;
            private readonly List<OwnedFrame> _pending;
            private readonly Action _resume;
            private ManualResetValueTaskSourceCore<bool> _source;
            private ConfiguredValueTaskAwaitable<FlushResult>.ConfiguredValueTaskAwaiter _awaiter;
            private int _owners;

            internal NamedPipeFlush(SendPump pump, List<OwnedFrame> pending)
            {
                _pump = pump;
                _pending = pending;
                _resume = Finish;
            }

            internal ValueTask Begin()
            {
                if (Volatile.Read(ref _owners) != 0)
                    return _pump.FlushAndReleaseAsync(_pending);

                _source.Reset();
                _owners = 2;
                var operation = new ValueTask(this, _source.Version);
                // The same isolation as an async method: even synchronous observer
                // or owner changes must not escape back to the next pump iteration.
                var launch = this;
                AsyncValueTaskMethodBuilder.Create().Start(ref launch);
                return operation;
            }

            void IAsyncStateMachine.MoveNext()
            {
                try
                {
                    _pump.WritePendingBatch(_pending);
                    _awaiter = _pump._output.FlushAsync(_pump._sessionCancellation)
                        .ConfigureAwait(false).GetAwaiter();
                }
                catch (Exception error)
                {
                    Publish(error);
                    return;
                }

                // Use OnCompleted rather than UnsafeOnCompleted: the BCL awaiter
                // must carry the current batch's ExecutionContext into settlement.
                if (_awaiter.IsCompleted)
                    Finish();
                else
                    _awaiter.OnCompleted(_resume);
            }

            private void Finish()
            {
                Exception? error = null;
                try
                {
                    var result = _awaiter.GetResult();
                    if (result.IsCanceled || result.IsCompleted)
                        throw CreateTransportClosedException();
                    _pump.ReleaseFlushedBatch(_pending);
                }
                catch (Exception failure)
                {
                    error = failure;
                }
                _awaiter = default;
                Publish(error);
            }

            private void Publish(Exception? error)
            {
                try
                {
                    if (error is null)
                        _source.SetResult(true);
                    else
                        _source.SetException(error);
                }
                finally
                {
                    Interlocked.Decrement(ref _owners);
                }
            }

            void IValueTaskSource.GetResult(short token)
            {
                try { _source.GetResult(token); }
                finally { Interlocked.Decrement(ref _owners); }
            }

            ValueTaskSourceStatus IValueTaskSource.GetStatus(short token) => _source.GetStatus(token);
            void IValueTaskSource.OnCompleted(Action<object?> continuation, object? state, short token,
                ValueTaskSourceOnCompletedFlags flags) => _source.OnCompleted(continuation, state, token, flags);

            void IAsyncStateMachine.SetStateMachine(IAsyncStateMachine stateMachine)
                => throw new InvalidOperationException();
        }
    }
}
