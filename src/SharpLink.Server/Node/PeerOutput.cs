using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using SharpLink.Client;

namespace SharpLink;

// The interceptor may stop waiting while a physical read is inside a codec.
// Arbitrate with the same result source the reader will inspect on return.
internal interface IOutputInterruption
{
    Exception? Interrupt(CancellationToken token);
}

internal interface IOutputLifetime
{
    Exception? Failure { get; }
    void ObserveOutput(IOutputInterruption? output);
    CancellationTokenRegistration Observe(CancellationToken token, Func<Exception> classify);
    CancellationTokenRegistration ObserveBudget(InterceptorBudget budget);
}

// The application can pause indefinitely after receiving an item. When the
// physical call ends, resume cleanup even without another MoveNext or Dispose.
// Never run the underlying iterator's DisposeAsync concurrently with MoveNext.
internal sealed class PeerOutput<T>(Func<IOutputLifetime, IAsyncEnumerable<T>> create) : IAsyncEnumerable<T>
{
    private int _claimed;

    public IAsyncEnumerator<T> GetAsyncEnumerator(CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _claimed, 1) != 0)
            throw new InvalidOperationException("An RPC stream can only be consumed once.");
        return new Reader(create, cancellationToken);
    }

    // A stage can keep either next's enumerable or an unstarted reader.
    // Serialize claiming it with closing the enclosing call, then let the
    // reader's own gate arbitrate the first pull and physical disposal.
    internal sealed class Continuation(CancellationToken token) : IAsyncEnumerable<T>
    {
        private readonly Lock _gate = new();
        private IAsyncEnumerable<T>? _source;
        private Reader? _reader;
        private CancellationTokenSource? _stop;
        private CancellationToken _token = token;
        private bool _closed;

        internal IAsyncEnumerable<T> Attach(IAsyncEnumerable<T> source)
        {
            lock (_gate)
            {
                if (_closed) throw new InvalidOperationException("The enclosing RPC has ended.");
                _source = source;
                return this;
            }
        }

        public IAsyncEnumerator<T> GetAsyncEnumerator(CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                var source = _source ?? throw new InvalidOperationException("The RPC stream is no longer available.");
                _source = null;
                // Give the physical pull its own signal. Closing a replacement
                // must not cancel the interceptor's successful logical call.
                _stop = cancellationToken.CanBeCanceled && cancellationToken != _token
                    ? CancellationTokenSource.CreateLinkedTokenSource(_token, cancellationToken)
                    : CancellationTokenSource.CreateLinkedTokenSource(_token);
                return _reader = new Reader(source.GetAsyncEnumerator(_stop.Token));
            }
        }

        internal Task? Close(InterceptorBudget budget)
        {
            lock (_gate)
            {
                _closed = true;
                _token = default;
                _source = null;
                var reader = _reader;
                _reader = null;
                var stop = _stop;
                _stop = null;
                if (stop == null) return null;
                var pending = reader?.Close(budget, stop);
                if (pending is { IsCompleted: false }) return DisposeAfterAsync(pending, stop);
                stop.Dispose();
                return pending;
            }

            static async Task DisposeAfterAsync(Task pending, CancellationTokenSource stop)
            {
                using (stop) await pending.ConfigureAwait(false);
            }
        }
    }

    private sealed class Reader : IAsyncEnumerator<T>, IOutputLifetime, IPhysicalOutput
    {
        private readonly Lock _gate = new();
        private IAsyncEnumerator<T>? _source;
        private Action? _onReleased;
        private Task? _release;
        private InterceptorBudget? _budget;
        private bool _moving, _finished;
        public Exception? Failure { get; private set; }
        public T Current { get; private set; } = default!;

        internal Reader(Func<IOutputLifetime, IAsyncEnumerable<T>> create, CancellationToken token)
            => _source = create(this).GetAsyncEnumerator(token);

        internal Reader(IAsyncEnumerator<T> source) => _source = source;

        void IPhysicalOutput.OnReleased(Action release) => _onReleased = release;

        public void ObserveOutput(IOutputInterruption? output) => _budget?.ObserveOutput(output);

        public CancellationTokenRegistration ObserveBudget(InterceptorBudget budget)
        {
            _budget = budget;
            return Observe(budget.WaitToken, budget.Failure);
        }

        public CancellationTokenRegistration Observe(CancellationToken token, Func<Exception> classify) =>
            token.Register(() =>
            {
                lock (_gate)
                {
                    if (_finished || _release != null || _budget?.AbandoningOutput == true) return;
                    Failure ??= _budget is { Token.IsCancellationRequested: true } budget ? budget.Failure() : classify();
                    if (!_moving) _release = Task.Run(ReleaseAsync);
                }
            });

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        public async ValueTask<bool> MoveNextAsync()
        {
            lock (_gate)
            {
                if (_moving) throw new InvalidOperationException("Concurrent RPC stream reads are forbidden.");
                if (Failure != null) ExceptionDispatchInfo.Throw(Failure);
                if (_finished || _release != null) return false;
                _moving = true;
            }
            bool yielded = false;
            try
            {
                if (!await _source!.MoveNextAsync().ConfigureAwait(false)) return false;
                Current = _source.Current;
                yielded = true;
                return true;
            }
            finally
            {
                lock (_gate)
                {
                    _moving = false;
                    _finished = !yielded;
                    if (yielded && Failure != null) _release ??= Task.Run(ReleaseAsync);
                }
                if (!yielded) Finish();
            }
        }

        private async Task ReleaseAsync()
        {
            try { await _source!.DisposeAsync().ConfigureAwait(false); }
            finally { Finish(); }
        }

        // Either the last MoveNext or the serialized Dispose owns this exit.
        // Keep Current and the terminal error available to a paused consumer,
        // but drop the iterator that captured request arguments and codecs.
        private void Finish()
        {
            _source = null;
            var release = _onReleased;
            _onReleased = null;
            if (release == null) return;
            if (_budget?.Pending is { IsCompleted: false } pending)
                _ = ReleaseAfterAsync(pending, release);
            else release();
        }

        private static async Task ReleaseAfterAsync(Task pending, Action release)
        {
            await pending.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            release();
        }

        // Only used for next's private reader. A detached MoveNext owns
        // the iterator until it exits, even if the replacement reached EOF.
        internal Task? Close(InterceptorBudget budget, CancellationTokenSource stop)
        {
            lock (_gate)
            {
                if (_finished || _release != null) return _release;
                Failure ??= new InvalidOperationException("The enclosing RPC has ended.");
                if (!_moving) return _release = Task.Run(ReleaseAsync);
                var drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _onReleased = drained.SetResult;
                return Task.WhenAll(drained.Task, budget.AbandonOutput(stop));
            }
        }

        public ValueTask DisposeAsync()
        {
            lock (_gate)
            {
                if (_moving) throw new InvalidOperationException("Wait for the pending RPC read before disposing.");
                _release ??= _finished ? Task.CompletedTask : Task.Run(ReleaseAsync);
                return new(_release);
            }
        }
    }
}
