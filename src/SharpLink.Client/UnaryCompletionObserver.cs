using System.Threading.Tasks.Sources;

namespace SharpLink.Client;

// Cross-thread bounded pooled observer for non-collectible Unary completions.
// Eliminates single-slot [ThreadStatic] PoolingAsyncValueTaskMethodBuilder misses across
// caller/IO threads and concurrent waves, and fuses meter-only telemetry completion with
// logical invocation release into one ValueTask source.
internal sealed class UnaryCompletionObserver<T> : IValueTaskSource<T>
{
    private const int PoolCapacity = 32;
    private static readonly UnaryCompletionObserver<T>?[] Pool = new UnaryCompletionObserver<T>?[PoolCapacity];

    private readonly Action _onCompleted;
    private ManualResetValueTaskSourceCore<T> _core;
    private ConfiguredValueTaskAwaitable<T>.ConfiguredValueTaskAwaiter _awaiter;
    private SharpLinkTelemetry.CallScope _scope;
    private SharpLinkClient? _logicalOwner;
    private bool _hasScope;

    private UnaryCompletionObserver()
    {
        _onCompleted = OnInnerCompleted;
    }

    // Caller must ensure !typeof(T).IsCollectible and !scope.HasActivity.
    internal static ValueTask<T> Observe(
        ValueTask<T> invocation,
        SharpLinkTelemetry.CallScope scope,
        SharpLinkClient logicalOwner)
    {
        if (invocation.IsCompleted)
            return CompleteSynchronously(invocation, scope, hasScope: true, logicalOwner);
        return AttachPending(invocation, scope, hasScope: true, logicalOwner);
    }

    // Caller must ensure !typeof(T).IsCollectible.
    internal static ValueTask<T> ObserveLogical(
        ValueTask<T> invocation,
        SharpLinkClient logicalOwner,
        bool consumeCompleted)
    {
        if (invocation.IsCompleted)
        {
            if (consumeCompleted)
                return CompleteSynchronously(invocation, default, hasScope: false, logicalOwner);
            logicalOwner.ReleaseDirectLogicalInvocation();
            return invocation;
        }
        return AttachPending(invocation, default, hasScope: false, logicalOwner);
    }

    private static ValueTask<T> CompleteSynchronously(
        ValueTask<T> invocation,
        SharpLinkTelemetry.CallScope scope,
        bool hasScope,
        SharpLinkClient logicalOwner)
    {
        try
        {
            var result = invocation.GetAwaiter().GetResult();
            if (hasScope)
                scope.Complete();
            return ValueTask.FromResult(result);
        }
        catch (OperationCanceledException exception)
        {
            if (hasScope)
                scope.Complete(exception);
            return exception.CancellationToken.IsCancellationRequested
                ? ValueTask.FromCanceled<T>(exception.CancellationToken)
                : ValueTask.FromException<T>(exception);
        }
        catch (Exception exception)
        {
            if (hasScope)
                scope.Complete(exception);
            return ValueTask.FromException<T>(exception);
        }
        finally
        {
            logicalOwner.ReleaseDirectLogicalInvocation();
        }
    }

    private static ValueTask<T> AttachPending(
        ValueTask<T> invocation,
        SharpLinkTelemetry.CallScope scope,
        bool hasScope,
        SharpLinkClient logicalOwner)
    {
        var observer = Rent();
        var version = observer._core.Version;
        var awaiter = invocation.ConfigureAwait(false).GetAwaiter();
        observer._awaiter = awaiter;
        observer._scope = scope;
        observer._hasScope = hasScope;
        observer._logicalOwner = logicalOwner;
        try
        {
            awaiter.UnsafeOnCompleted(observer._onCompleted);
        }
        catch
        {
            // Only let the outer launch catch clean up if OnInnerCompleted did not already run.
            if (observer._logicalOwner is not null)
            {
                observer._awaiter = default;
                observer._scope = default;
                observer._hasScope = false;
                observer._logicalOwner = null;
                throw;
            }
            return new ValueTask<T>(observer, version);
        }
        return new ValueTask<T>(observer, version);
    }

    private void OnInnerCompleted()
    {
        var awaiter = _awaiter;
        var scope = _scope;
        var hasScope = _hasScope;
        var logicalOwner = _logicalOwner;
        _awaiter = default;
        _scope = default;
        _hasScope = false;
        _logicalOwner = null;

        T result = default!;
        Exception? failure = null;
        try
        {
            result = awaiter.GetResult();
            if (hasScope)
                scope.Complete();
        }
        catch (Exception exception)
        {
            failure = exception;
            if (hasScope)
                scope.Complete(exception);
        }
        finally
        {
            logicalOwner?.ReleaseDirectLogicalInvocation();
        }

        if (failure is not null)
            _core.SetException(failure);
        else
            _core.SetResult(result);
    }

    public T GetResult(short token)
    {
        try
        {
            return _core.GetResult(token);
        }
        finally
        {
            _core.Reset();
            Return(this);
        }
    }

    public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);

    public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        => _core.OnCompleted(continuation, state, token, flags);

    private static UnaryCompletionObserver<T> Rent()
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
        return new UnaryCompletionObserver<T>();
    }

    private static void Return(UnaryCompletionObserver<T> observer)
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
