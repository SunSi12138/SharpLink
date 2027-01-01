internal static partial class Matrix
{
    private sealed record Terminal(int Items, int Ends, int Cancellations, int Disposals);

    // Count at the enumerator boundary. An iterator's finally alone cannot detect
    // a repeated DisposeAsync or a second read after an end.
    private sealed class Slot<T>(IAsyncEnumerable<T> source) : IAsyncEnumerable<T>, IAsyncEnumerator<T>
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

    private static async Task<object> CreditRace<T, R, P>(Scope scope, Calls<T, R, P> calls)
    {
        var ct = scope.Guard;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var credited = Signal();
        var observed = Signal();
        async IAsyncEnumerable<T> Right([EnumeratorCancellation] CancellationToken token = default)
        {
            yield return calls.Encode(8);
            // The native sender calls MoveNext only after receiving credit. Hold
            // this second pull open until cancellation reaches this very slot.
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
            await credited.Task.WaitAsync(ct);
            inputBytes = scope.Remote.ReservedStreamBytes;
            outputBytes = scope.Peer.ReservedStreamBytes;
            Check(inputBytes == Store.Window && outputBytes == Store.Window &&
                !pending.IsCompleted && !observed.Task.IsCompleted, "Missing simultaneous input and output grants.");
            await cancel.CancelAsync();
            await observed.Task.WaitAsync(ct);
            try { _ = await pending.WaitAsync(ct); throw new InvalidDataException("Missing cancellation."); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        }
        return new
        {
            inputBytes, outputBytes,
            left = await left.ObserveAsync(new(2, 1, 0, 1), ct),
            right = await right.ObserveAsync(new(1, 0, 1, 1), ct),
            output = await output.ObserveAsync(new(2, 0, 1, 1), ct)
        };
    }
}
