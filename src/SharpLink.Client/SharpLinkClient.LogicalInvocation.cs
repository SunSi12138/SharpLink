using System.Runtime.CompilerServices;

namespace SharpLink.Client;

internal sealed partial class SharpLinkClient
{
    internal void ReleaseDirectLogicalInvocation() => Interlocked.Decrement(ref _activeLogicalInvocations);

    private readonly struct DirectLogicalInvocationRelease(SharpLinkClient? owner) : IDisposable
    {
        public void Dispose() => owner?.ReleaseDirectLogicalInvocation();
    }

    private readonly record struct ObservedUnaryLaunch<T>(
        ValueTask<T> Invocation,
        bool ConsumeObserverBeforeHandoff = false);

    internal int Temporary1179LogicalCount => Volatile.Read(ref _activeLogicalInvocations);

    internal ValueTask<int> Temporary1179Handoff(ValueTask<int> receipt)
    {
        Interlocked.Increment(ref _activeLogicalInvocations);
        return CompleteObservedLogicalInvocation(new ObservedUnaryLaunch<int>(receipt, ConsumeObserverBeforeHandoff: true));
    }

    private ValueTask<T> CompleteObservedLogicalInvocation<T>(ObservedUnaryLaunch<T> launch)
    {
        if (!launch.ConsumeObserverBeforeHandoff)
            return CompleteLogicalInvocation(launch.Invocation);

        // Consume the newly pooled observer even when it completed during launch.
        // The ready public result must not retain the observer's Activity or context.
        var invocation = launch.Invocation;
        return invocation.IsCompleted
            ? AwaitLogicalInvocationAsync(invocation)
            : AwaitPooledLogicalInvocationAsync(invocation);
    }

    private ValueTask<T> CompleteLogicalInvocation<T>(ValueTask<T> invocation)
    {
        if (invocation.IsCompleted)
        {
            Interlocked.Decrement(ref _activeLogicalInvocations);
            return invocation;
        }
        // The pooling builder uses thread-static state-machine caches. A collectible
        // result would make the cache itself collectible (dotnet/runtime#134983).
        return typeof(T).IsCollectible
            ? AwaitLogicalInvocationAsync(invocation)
            : AwaitPooledLogicalInvocationAsync(invocation);
    }

    private ValueTask CompleteLogicalInvocation(ValueTask invocation)
    {
        if (invocation.IsCompleted)
        {
            Interlocked.Decrement(ref _activeLogicalInvocations);
            return invocation;
        }
        return AwaitLogicalInvocationAsync(invocation);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<T> AwaitPooledLogicalInvocationAsync<T>(ValueTask<T> invocation)
    {
        try { return await invocation.ConfigureAwait(false); }
        finally { Interlocked.Decrement(ref _activeLogicalInvocations); }
    }

    private async ValueTask<T> AwaitLogicalInvocationAsync<T>(ValueTask<T> invocation)
    {
        try { return await invocation.ConfigureAwait(false); }
        finally { Interlocked.Decrement(ref _activeLogicalInvocations); }
    }

    private async ValueTask AwaitLogicalInvocationAsync(ValueTask invocation)
    {
        try { await invocation.ConfigureAwait(false); }
        finally { Interlocked.Decrement(ref _activeLogicalInvocations); }
    }

    private IAsyncEnumerable<T> CompleteLogicalInvocation<T>(IAsyncEnumerable<T> invocation)
        => new LogicalInvocationAsyncEnumerable<T>(this, invocation);

    private sealed class LogicalInvocationAsyncEnumerable<T>(
        SharpLinkClient client,
        IAsyncEnumerable<T> invocation) : IAsyncEnumerable<T>, IAsyncEnumerator<T>
    {
        private int _enumerated;
        private int _completed;
        private IAsyncEnumerator<T>? _enumerator;

        public IAsyncEnumerator<T> GetAsyncEnumerator(CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _enumerated, 1) != 0)
                throw new InvalidOperationException("A logical RPC stream can only be enumerated once.");
            try
            {
                _enumerator = invocation.GetAsyncEnumerator(cancellationToken);
                return this;
            }
            catch
            {
                Complete();
                throw;
            }
        }

        public T Current => (_enumerator ?? throw new InvalidOperationException(
            "The logical RPC stream has not been enumerated.")).Current;

        public ValueTask<bool> MoveNextAsync()
        {
            try
            {
                var move = (_enumerator ?? throw new InvalidOperationException(
                    "The logical RPC stream has not been enumerated.")).MoveNextAsync();
                if (!move.IsCompletedSuccessfully)
                {
                    // The generated outer iterator consumes this internal move once.
                    // Keep its normal builder for collectible generic closures.
                    return move.IsCompleted || typeof(T).IsCollectible
                        ? AwaitMoveNextAsync(move)
                        : AwaitPooledMoveNextAsync(move);
                }
                var hasNext = move.Result;
                if (!hasNext)
                    Complete();
                return ValueTask.FromResult(hasNext);
            }
            catch
            {
                Complete();
                throw;
            }
        }

        public ValueTask DisposeAsync()
        {
            try
            {
                var dispose = _enumerator?.DisposeAsync() ?? ValueTask.CompletedTask;
                if (!dispose.IsCompleted)
                    return AwaitDisposeAsync(dispose);
                Complete();
                return dispose;
            }
            catch
            {
                Complete();
                throw;
            }
        }

        private async ValueTask<bool> AwaitMoveNextAsync(ValueTask<bool> move)
        {
            var hasNext = false;
            try { return hasNext = await move.ConfigureAwait(false); }
            finally { if (!hasNext) Complete(); }
        }

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        private async ValueTask<bool> AwaitPooledMoveNextAsync(ValueTask<bool> move)
        {
            var hasNext = false;
            try { return hasNext = await move.ConfigureAwait(false); }
            finally { if (!hasNext) Complete(); }
        }

        private async ValueTask AwaitDisposeAsync(ValueTask dispose)
        {
            try { await dispose.ConfigureAwait(false); }
            finally { Complete(); }
        }

        private void Complete()
        {
            if (Interlocked.Exchange(ref _completed, 1) == 0)
                Interlocked.Decrement(ref client._activeLogicalInvocations);
        }
    }
}
