namespace SharpLink.Client;

// Only the private retry loop uses this builder. Keep one compiler-generated retry
// algorithm while selecting the stock non-pooling builder for collectible closures.
// The compiler calls Start on the builder field before executing the state machine.
internal struct RetryValueTaskMethodBuilder<TResult>
{
    private AsyncValueTaskMethodBuilder<TResult> _ordinary;
    private PoolingAsyncValueTaskMethodBuilder<TResult> _pooled;
    private bool _usePooling;

    public static RetryValueTaskMethodBuilder<TResult> Create() => default;

    public ValueTask<TResult> Task => _usePooling ? _pooled.Task : _ordinary.Task;

    public void Start<TStateMachine>(ref TStateMachine stateMachine)
        where TStateMachine : IAsyncStateMachine
    {
        // The closed state machine includes the request and result generic types.
        // Do not instantiate a pooled state-machine box for collectible types:
        // the runtime's thread-static cache can otherwise keep their ALC alive.
        _usePooling = !typeof(TStateMachine).IsCollectible && !typeof(TResult).IsCollectible;
        if (_usePooling)
            _pooled.Start(ref stateMachine);
        else
            _ordinary.Start(ref stateMachine);
    }

    public void SetStateMachine(IAsyncStateMachine stateMachine)
    {
        if (_usePooling)
            _pooled.SetStateMachine(stateMachine);
        else
            _ordinary.SetStateMachine(stateMachine);
    }

    public void SetResult(TResult result)
    {
        if (_usePooling)
            _pooled.SetResult(result);
        else
            _ordinary.SetResult(result);
    }

    public void SetException(Exception exception)
    {
        if (_usePooling)
            _pooled.SetException(exception);
        else
            _ordinary.SetException(exception);
    }

    public void AwaitOnCompleted<TAwaiter, TStateMachine>(
        ref TAwaiter awaiter, ref TStateMachine stateMachine)
        where TAwaiter : INotifyCompletion
        where TStateMachine : IAsyncStateMachine
    {
        if (_usePooling)
            _pooled.AwaitOnCompleted(ref awaiter, ref stateMachine);
        else
            _ordinary.AwaitOnCompleted(ref awaiter, ref stateMachine);
    }

    public void AwaitUnsafeOnCompleted<TAwaiter, TStateMachine>(
        ref TAwaiter awaiter, ref TStateMachine stateMachine)
        where TAwaiter : ICriticalNotifyCompletion
        where TStateMachine : IAsyncStateMachine
    {
        if (_usePooling)
            _pooled.AwaitUnsafeOnCompleted(ref awaiter, ref stateMachine);
        else
            _ordinary.AwaitUnsafeOnCompleted(ref awaiter, ref stateMachine);
    }
}
