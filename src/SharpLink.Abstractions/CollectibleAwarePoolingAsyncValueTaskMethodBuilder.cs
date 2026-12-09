using System.Runtime.CompilerServices;

namespace SharpLink.Abstractions;

// Use one async implementation while selecting the stock non-pooling builder for
// collectible closures. The other path uses the runtime's built-in pooling builder.
// The compiler calls Start on the builder field before executing the state machine.
internal struct CollectibleAwarePoolingAsyncValueTaskMethodBuilder<TResult>
{
    private AsyncValueTaskMethodBuilder<TResult> _ordinary;
    private PoolingAsyncValueTaskMethodBuilder<TResult> _pooled;
    private bool _usePooling;

    public static CollectibleAwarePoolingAsyncValueTaskMethodBuilder<TResult> Create() => default;

    public ValueTask<TResult> Task => _usePooling ? _pooled.Task : _ordinary.Task;

    public void Start<TStateMachine>(ref TStateMachine stateMachine)
        where TStateMachine : IAsyncStateMachine
    {
        // The runtime builder stores state-machine boxes in a thread-static cache.
        // Do not use it for collectible generic closures (dotnet/runtime#134983).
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
