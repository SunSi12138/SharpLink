namespace SharpLink.Client;

[AsyncMethodBuilder(typeof(RetryValueTaskMethodBuilder<>))]
internal readonly struct RetryInvocationHandoff<TResult>(
    ValueTask<TResult> invocation, SharpLinkException? unpublishedFault)
{
    internal SharpLinkException? UnpublishedFault => unpublishedFault;

    // Interceptors and telemetry still use the private pooled fault publication.
    internal ValueTask<TResult> AsValueTask()
    {
        if (unpublishedFault is null)
            return invocation;

        var builder = PoolingAsyncValueTaskMethodBuilder<TResult>.Create();
        builder.SetException(unpublishedFault);
        return builder.Task;
    }

    public ValueTaskAwaiter<TResult> GetAwaiter() => AsValueTask().GetAwaiter();
}

// Only the private retry loop uses this builder. Keep one compiler-generated retry
// algorithm while selecting the stock non-pooling builder for collectible closures.
internal struct RetryValueTaskMethodBuilder<TResult>
{
    private enum Mode : byte
    {
        Ordinary,
        PoolBeforeAwait,
        PoolAfterAwait
    }

    private AsyncValueTaskMethodBuilder<TResult> _ordinary;
    private PoolingAsyncValueTaskMethodBuilder<TResult> _pooled;
    private SharpLinkException? _unpublishedFault;
    private Mode _mode;

    public static RetryValueTaskMethodBuilder<TResult> Create() => default;

    public RetryInvocationHandoff<TResult> Task => _unpublishedFault is { } error
        ? new(default, error)
        : new(_mode == Mode.Ordinary ? _ordinary.Task : _pooled.Task, null);

    public void Start<TStateMachine>(ref TStateMachine stateMachine)
        where TStateMachine : IAsyncStateMachine
    {
        // The closed state machine includes the request and result generic types.
        // Do not instantiate a pooled state-machine box for collectible types:
        // the runtime's thread-static cache can otherwise keep their ALC alive.
        _mode = !typeof(TStateMachine).IsCollectible && !typeof(TResult).IsCollectible
            ? Mode.PoolBeforeAwait : Mode.Ordinary;
        if (_mode == Mode.Ordinary)
            _ordinary.Start(ref stateMachine);
        else
            _pooled.Start(ref stateMachine);
    }

    public void SetStateMachine(IAsyncStateMachine stateMachine)
    {
        if (_mode != Mode.Ordinary)
            _pooled.SetStateMachine(stateMachine);
        else
            _ordinary.SetStateMachine(stateMachine);
    }

    public void SetResult(TResult result)
    {
        if (_mode != Mode.Ordinary)
            _pooled.SetResult(result);
        else
            _ordinary.SetResult(result);
    }

    public void SetException(Exception exception)
    {
        if (_mode == Mode.PoolBeforeAwait && exception is SharpLinkException { Code: SharpLinkErrorCode.Unavailable } unavailable)
            _unpublishedFault = unavailable;
        else if (_mode == Mode.Ordinary)
            _ordinary.SetException(exception);
        else
            _pooled.SetException(exception);
    }

    public void AwaitOnCompleted<TAwaiter, TStateMachine>(
        ref TAwaiter awaiter, ref TStateMachine stateMachine)
        where TAwaiter : INotifyCompletion
        where TStateMachine : IAsyncStateMachine
    {
        if (_mode == Mode.Ordinary)
        {
            _ordinary.AwaitOnCompleted(ref awaiter, ref stateMachine);
        }
        else
        {
            // Mark the first suspension before the runtime copies the state machine into its box.
            _mode = Mode.PoolAfterAwait;
            _pooled.AwaitOnCompleted(ref awaiter, ref stateMachine);
        }
    }

    public void AwaitUnsafeOnCompleted<TAwaiter, TStateMachine>(
        ref TAwaiter awaiter, ref TStateMachine stateMachine)
        where TAwaiter : ICriticalNotifyCompletion
        where TStateMachine : IAsyncStateMachine
    {
        if (_mode == Mode.Ordinary)
        {
            _ordinary.AwaitUnsafeOnCompleted(ref awaiter, ref stateMachine);
        }
        else
        {
            _mode = Mode.PoolAfterAwait;
            _pooled.AwaitUnsafeOnCompleted(ref awaiter, ref stateMachine);
        }
    }
}
