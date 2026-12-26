using System.Runtime.CompilerServices;
using System.Threading.Tasks.Sources;

namespace SharpLink.Abstractions;

// Cross-thread bounded pooled single-stage observer for client-side response-only
// typed interceptors. Replaces the 2-stage UnaryStageLease (2 StageReceipts + lock)
// on the common single response-hook shape, cutting abnormal-terminal exception hops
// and eliminating cross-thread [ThreadStatic] builder misses.
internal sealed class ClientResponseOnlyObserver<TResponse> : IValueTaskSource<TResponse>
{
    private const int PoolCapacity = 32;
    private static readonly ClientResponseOnlyObserver<TResponse>?[] Pool =
        new ClientResponseOnlyObserver<TResponse>?[PoolCapacity];
    private static readonly ContextCallback TransformInContext =
        static state => ((ClientResponseOnlyObserver<TResponse>)state!).RunTransform();

    private readonly Action _onCompleted;
    private ManualResetValueTaskSourceCore<TResponse> _core;
    private ConfiguredValueTaskAwaitable<TResponse>.ConfiguredValueTaskAwaiter _awaiter;
    private UnaryInterceptorStage _stage;
    private SharpLinkUnaryCallContext _context;
    private ExecutionContext? _executionContext;
    private TResponse _pendingResult = default!;
    private Exception? _transformFailure;

    private ClientResponseOnlyObserver()
    {
        _onCompleted = OnInnerCompleted;
    }

    // Caller must ensure !typeof(TResponse).IsCollectible.
    internal static ValueTask<TResponse> Attach(
        UnaryInterceptorStage stage,
        ValueTask<TResponse> pending,
        SharpLinkUnaryCallContext context)
    {
        var observer = Rent();
        var version = observer._core.Version;
        var awaiter = pending.ConfigureAwait(false).GetAwaiter();
        observer._awaiter = awaiter;
        observer._stage = stage;
        observer._context = context;
        observer._executionContext = ExecutionContext.Capture();
        awaiter.UnsafeOnCompleted(observer._onCompleted);
        return new ValueTask<TResponse>(observer, version);
    }

    private void OnInnerCompleted()
    {
        var awaiter = _awaiter;
        var executionContext = _executionContext;
        _awaiter = default;
        _executionContext = null;

        TResponse result;
        try
        {
            result = awaiter.GetResult();
        }
        catch (Exception failure)
        {
            _stage = default;
            _context = default;
            _pendingResult = default!;
            _transformFailure = null;
            _core.SetException(failure);
            return;
        }

        // A late physical success still drains, but must not call a success hook after
        // the call stopped waiting.
        var context = _context;
        if (context.CancellationToken.IsCancellationRequested ||
            (context.Call.Deadline.HasValue && context.Call.Clock is { } clock &&
             context.Call.Deadline.IsExpired(clock)))
        {
            _stage = default;
            _context = default;
            _pendingResult = default!;
            _transformFailure = null;
            _core.SetResult(result);
            return;
        }

        _pendingResult = result;
        _transformFailure = null;
        if (executionContext is null)
            RunTransform();
        else
            ExecutionContext.Run(executionContext, TransformInContext, this);

        var finalResult = _pendingResult;
        var transformFailure = _transformFailure;
        _stage = default;
        _context = default;
        _pendingResult = default!;
        _transformFailure = null;

        if (transformFailure is not null)
            _core.SetException(transformFailure);
        else
            _core.SetResult(finalResult);
    }

    private void RunTransform()
    {
        try
        {
            _pendingResult = _stage.Transform(_pendingResult, _context);
        }
        catch (Exception failure)
        {
            _transformFailure = failure;
        }
    }

    public TResponse GetResult(short token)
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

    private static ClientResponseOnlyObserver<TResponse> Rent()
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
        return new ClientResponseOnlyObserver<TResponse>();
    }

    private static void Return(ClientResponseOnlyObserver<TResponse> observer)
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
