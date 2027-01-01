internal static partial class Matrix
{
    private sealed record Terminal(int Items, int Ends, int Cancellations, int Disposals);

    // Count at the enumerator boundary. An iterator's finally alone cannot detect
    // a repeated DisposeAsync or a second read after an end.
    private sealed class Slot<T>(IAsyncEnumerable<T> source, Func<Task>? beforeSecond = null)
        : IAsyncEnumerable<T>, IAsyncEnumerator<T>
    {
        private IAsyncEnumerator<T>? _reader;
        private CancellationToken _token;
        private int _items, _ends, _cancellations, _disposals;
        private readonly TaskCompletionSource _disposed = Signal();

        public T Current => _reader!.Current;

        public IAsyncEnumerator<T> GetAsyncEnumerator(CancellationToken cancellationToken = default)
        {
            Check(_reader is null, "Reopened a stream slot.");
            _token = cancellationToken;
            _reader = source.GetAsyncEnumerator(cancellationToken);
            return this;
        }

        public async ValueTask<bool> MoveNextAsync()
        {
            if (_items == 1 && beforeSecond != null) await beforeSecond();
            try
            {
                bool moved = await _reader!.MoveNextAsync();
                if (moved) Interlocked.Increment(ref _items);
                else Interlocked.Increment(ref _ends);
                return moved;
            }
            catch (OperationCanceledException) when (_token.IsCancellationRequested)
            {
                Interlocked.Increment(ref _cancellations);
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref _disposals);
            await _reader!.DisposeAsync();
            _disposed.TrySetResult();
        }

        internal async Task<Terminal> ObserveAsync(Terminal expected, CancellationToken ct)
        {
            await _disposed.Task.WaitAsync(ct);
            var actual = new Terminal(_items, _ends, _cancellations, _disposals);
            Check(actual == expected, $"Unexpected slot terminal: {actual}, expected {expected}.");
            return actual;
        }
    }

    // Only armed during replay. Observe the real service enumerators, including
    // the output passed back to the generated stub, independently of the client.
    internal sealed class JoinProbe(bool cancelFirst, CancellationToken guard) : IDisposable
    {
        private Slot<int>? _left, _right, _output;
        private CancellationTokenRegistration _watch;
        private readonly TaskCompletionSource _cancelled = Signal();
        internal readonly TaskCompletionSource Requesting = Signal();

        internal IAsyncEnumerable<int> Wrap(
            Func<IAsyncEnumerable<int>, IAsyncEnumerable<int>, CancellationToken, IAsyncEnumerable<int>> join,
            IAsyncEnumerable<int> left, IAsyncEnumerable<int> right, CancellationToken token)
        {
            // Register before opening the native input. Its cancellation callbacks
            // run before this one, so the second read sees the actual cancelled call.
            if (cancelFirst) _watch = token.Register(() => _cancelled.TrySetResult());
            _left = new(left);
            _right = new(right, cancelFirst ? WaitForCancel : null);
            _output = new(join(_left, _right, token));
            return _output;
        }

        private async Task WaitForCancel()
        {
            Check(!_cancelled.Task.IsCompleted, "Call cancelled before reaching the credit barrier.");
            Requesting.SetResult();
            await _cancelled.Task.WaitAsync(guard);
        }

        internal async Task<object> ObserveAsync() => new
        {
            left = await _left!.ObserveAsync(new(2, 1, 0, 1), guard),
            right = await _right!.ObserveAsync(new(1, 0, 1, 1), guard),
            output = await _output!.ObserveAsync(new(2, 0, 1, 1), guard)
        };

        public void Dispose() => _watch.Dispose();
    }

    private static async Task<object> CreditRace<T, R, P>(Scope scope, Calls<T, R, P> calls, bool cancelFirst)
    {
        var ct = scope.Guard;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var probe = new JoinProbe(cancelFirst, ct);
        Interlocked.Exchange(ref scope.Current.NextProbe, probe);
        var credited = Signal();
        var observed = Signal();
        int pausedCancellations = 0;
        async IAsyncEnumerable<T> Right([EnumeratorCancellation] CancellationToken token = default)
        {
            // If cancellation wins, the sender is waiting for credit outside
            // MoveNext. Observe the cancelled token at disposal, not a fake throw.
            try { yield return calls.Encode(8); }
            finally
            {
                if (token.IsCancellationRequested) Interlocked.Increment(ref pausedCancellations);
            }
            using var watch = token.Register(() => observed.TrySetResult());
            credited.SetResult();
            await observed.Task.WaitAsync(ct);
            token.ThrowIfCancellationRequested();
            yield return calls.Encode(9);
        }

        var left = new Slot<T>(calls.Items(3, 4));
        var right = new Slot<T>(Right());
        var output = new Slot<R>(calls.Join(left, right, cancel.Token));
        int inputBytes, outputBytes;
        await using (var reader = output.GetAsyncEnumerator(cancel.Token))
        {
            foreach (int n in new[] { 7, -8 })
                Check(await reader.MoveNextAsync() && calls.Decode(reader.Current) == n, "Wrong credit race prefix.");
            Check(!credited.Task.IsCompleted && scope.Peer.ReservedStreamBytes == 0 &&
                scope.Remote.ReservedStreamBytes == 0, "The final pull started without new credit.");
            var pending = reader.MoveNextAsync().AsTask();
            await (cancelFirst ? probe.Requesting.Task : credited.Task).WaitAsync(ct);
            inputBytes = scope.Remote.ReservedStreamBytes;
            outputBytes = scope.Peer.ReservedStreamBytes;
            Check(inputBytes == (cancelFirst ? 0 : Store.Window) && outputBytes == Store.Window &&
                !pending.IsCompleted && !observed.Task.IsCompleted, "Wrong grants at the cancellation barrier.");
            await cancel.CancelAsync();
            if (!cancelFirst) await observed.Task.WaitAsync(ct);
            try { _ = await pending.WaitAsync(ct); throw new InvalidDataException("Missing cancellation."); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        }

        var rightTerminal = await right.ObserveAsync(new(1, 0, cancelFirst ? 0 : 1, 1), ct);
        Check(credited.Task.IsCompleted == !cancelFirst && pausedCancellations == (cancelFirst ? 1 : 0),
            "Wrong right-slot pull or disposal after cancellation.");
        return new
        {
            inputBytes, outputBytes, pausedCancellations,
            left = await left.ObserveAsync(new(2, 1, 0, 1), ct),
            right = rightTerminal,
            output = await output.ObserveAsync(new(2, 0, 1, 1), ct),
            server = await probe.ObserveAsync()
        };
    }
}
