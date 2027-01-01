using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;

namespace SharpLink;

internal interface IOutputLifetime
{
    Exception? Failure { get; }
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

    private sealed class Reader : IAsyncEnumerator<T>, IOutputLifetime
    {
        private readonly Lock _gate = new();
        private readonly IAsyncEnumerator<T> _source;
        private Task? _release;
        private InterceptorBudget? _budget;
        private bool _moving, _finished;
        public Exception? Failure { get; private set; }
        public T Current { get; private set; } = default!;

        internal Reader(Func<IOutputLifetime, IAsyncEnumerable<T>> create, CancellationToken token)
            => _source = create(this).GetAsyncEnumerator(token);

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
                    if (_finished || _release != null) return;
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
                if (!await _source.MoveNextAsync().ConfigureAwait(false)) return false;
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
            }
        }

        private async Task ReleaseAsync() => await _source.DisposeAsync().ConfigureAwait(false);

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
