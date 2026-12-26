using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading.Tasks.Sources;

namespace SharpLink.Abstractions;

// A detached response hook owns one physical observation. Its public receipt can
// be abandoned, consumed inline by a continuation, or held past the next call.
internal sealed class ClientResponseOnlyObserver<TResponse> : IUnaryResultSource<TResponse>, IUnaryInputObserver<TResponse>
{
    private const int PoolCapacity = 32;
    private static readonly bool CanPool = !typeof(ClientResponseOnlyObserver<TResponse>).IsCollectible;
    private static readonly ClientResponseOnlyObserver<TResponse>?[] Pool =
        new ClientResponseOnlyObserver<TResponse>?[PoolCapacity];
    private static readonly ContextCallback ConsumeInContext =
        static state => ((ClientResponseOnlyObserver<TResponse>)state!).Consume();
    private static readonly ContextCallback TransformInContext =
        static state => ((ClientResponseOnlyObserver<TResponse>)state!).Transform();

    private readonly Lock _gate = new();
    private readonly Action _onCompleted;
    private UnaryResultCore<TResponse> _core;
    private ValueTask<TResponse> _input;
    private UnaryFailureInput<TResponse> _failedInput;
    private ExceptionDispatchInfo? _failure;
    private UnaryInterceptorStage _stage;
    private SharpLinkUnaryCallContext _context;
    private ExecutionContext? _terminalContext;
    private ExecutionContext? _responseContext;
    private TResponse _result = default!;
    private bool _synchronousFailure;
    private bool _registered;
    private bool _registering;
    private bool _published;
    private bool _claimed;
    private bool _consumed;

    private ClientResponseOnlyObserver() => _onCompleted = OnInnerCompleted;

    internal static ValueTask<TResponse> Failed(Exception failure)
    {
        // No faulted Task to go unobserved if the detached result is dropped.
        var observer = Rent();
        observer._synchronousFailure = true;
        observer._failure = ExceptionDispatchInfo.Capture(failure);
        observer.Publish();
        return new(observer, observer._core.Version);
    }

    internal static ValueTask<TResponse> Attach(
        UnaryInterceptorStage stage, ValueTask<TResponse> pending, SharpLinkUnaryCallContext context,
        ExecutionContext? terminalContext)
    {
        var observer = Rent();
        var version = observer._core.Version;
        var awaiter = pending.ConfigureAwait(false).GetAwaiter();
        observer._input = pending;
        observer._stage = stage;
        observer._context = context;
        observer._terminalContext = terminalContext;
        observer._responseContext = ExecutionContext.Capture();
        awaiter.UnsafeOnCompleted(observer._onCompleted);
        return new(observer, version);
    }

    private void OnInnerCompleted()
    {
        try
        {
            RunInContext(_terminalContext, ConsumeInContext);
            if (_failure is null)
                RunInContext(_responseContext, TransformInContext);
        }
        catch (Exception exception)
        {
            _failedInput = default;
            _failure = ExceptionDispatchInfo.Capture(exception);
        }
        _input = default;
        _terminalContext = null;
        _responseContext = null;
        _stage = default;
        _context = default;
        Publish();
    }

    private void RunInContext(ExecutionContext? context, ContextCallback callback)
    {
        if (context is not null)
        {
            ExecutionContext.Run(context, callback, this);
            return;
        }

        // Suppressed flow has no captured context. Still restore the completing
        // thread's ambient after each user callback, as an async method would.
        var launch = new CallbackLaunch(callback, this);
        AsyncValueTaskMethodBuilder.Create().Start(ref launch);
    }

    private struct CallbackLaunch(ContextCallback callback, object state) : IAsyncStateMachine
    {
        public void MoveNext() => callback(state);
        public void SetStateMachine(IAsyncStateMachine stateMachine) => throw new InvalidOperationException();
    }

    void IUnaryInputObserver<TResponse>.BindFailure(Action callback, IUnaryResultSource<TResponse> source, short token)
    {
        if (ReferenceEquals(callback, _onCompleted))
            _failedInput.Bind(_input, source, token);
    }

    private void Consume()
    {
        if (_failedInput.IsBound)
            _result = _failedInput.Consume(out _failure);
        else
            _result = _input.GetAwaiter().GetResult();
    }

    private void Transform()
        => _result = RpcGeneratedUnaryInterceptors.ApplyResponseOnlyStage(_stage, _result, _context);

    private void Publish()
    {
        var failure = _failure;
        var result = _result;
        _result = default!;
        _failure = null;
        try
        {
            if (failure is null)
                _core.SetResult(result);
            else
                _core.SetFailure(failure, _gate, this);
        }
        finally
        {
            lock (_gate)
            {
                _published = true;
                TryRecycle();
            }
        }
    }

    public TResponse GetResult(short token)
    {
        lock (_gate)
            _core.ClaimUnderGate(token, ref _claimed);
        try { return _core.GetResult(token); }
        finally
        {
            lock (_gate)
            {
                _consumed = true;
                TryRecycle();
            }
        }
    }

    TResponse IUnaryResultSource<TResponse>.Consume(short token, out ExceptionDispatchInfo? failure)
    {
        lock (_gate)
        {
            failure = _core.ClaimFailureUnderGate(token, ref _claimed);
            _consumed = true;
            TryRecycle();
            return default!;
        }
    }

    public ValueTaskSourceStatus GetStatus(short token)
    {
        lock (_gate)
        {
            // Detached inline failures previously used ValueTask.FromException,
            // including user-thrown cancellation. Keep the distinction visible
            // through IsFaulted and AsTask without changing a pending completion.
            var status = _core.GetStatus(token);
            return _synchronousFailure && status == ValueTaskSourceStatus.Canceled
                ? ValueTaskSourceStatus.Faulted
                : status;
        }
    }

    public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
    {
        ArgumentNullException.ThrowIfNull(continuation);
        lock (_gate)
        {
            if (token != _core.Version || _registered || _claimed)
                throw new InvalidOperationException("Invalid Unary result observer.");
            _registered = _registering = true;
            if (flags == ValueTaskSourceOnCompletedFlags.None)
                _core.RegisterUnderGate(state, this);
        }
        try { _core.OnCompleted(continuation, state, token, flags); }
        finally
        {
            lock (_gate)
            {
                _registering = false;
                TryRecycle();
            }
        }
    }

    private void TryRecycle()
    {
        // Never reset while SetResult, GetResult or OnCompleted can still use the
        // source. Retire permanently before a public short token could repeat.
        if (!_published || !_consumed || _registering || _core.Version == -1)
            return;
        _core.Reset();
        _synchronousFailure = _registered = _claimed = _published = _consumed = false;
        if (!CanPool)
            return;
        var home = Environment.CurrentManagedThreadId & (PoolCapacity - 1);
        for (var offset = 0; offset < PoolCapacity; offset++)
        {
            ref var slot = ref Pool[(home + offset) & (PoolCapacity - 1)];
            if (Volatile.Read(ref slot) is null &&
                Interlocked.CompareExchange(ref slot, this, null) is null)
                return;
        }
    }

    private static ClientResponseOnlyObserver<TResponse> Rent()
    {
        if (!CanPool)
            return new();
        var home = Environment.CurrentManagedThreadId & (PoolCapacity - 1);
        for (var offset = 0; offset < PoolCapacity; offset++)
        {
            ref var slot = ref Pool[(home + offset) & (PoolCapacity - 1)];
            if (Volatile.Read(ref slot) is not null &&
                Interlocked.Exchange(ref slot, null) is { } candidate)
                return candidate;
        }
        return new();
    }
}
