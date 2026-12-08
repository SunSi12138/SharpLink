namespace SharpLink.Client;

// An untimed send and an already-completed timed send keep the ordinary
// synchronous builder path. Select pooling only before registering a suspension.
internal struct PlainOneWayValueTaskMethodBuilder
{
    private AsyncValueTaskMethodBuilder _ordinary;
    private PoolingAsyncValueTaskMethodBuilder _pooled;
    private bool _usesPooling;

    public static PlainOneWayValueTaskMethodBuilder Create() => default;

    public ValueTask Task => _usesPooling ? _pooled.Task : _ordinary.Task;

    public void Start<TStateMachine>(ref TStateMachine stateMachine)
        where TStateMachine : IAsyncStateMachine
        => _ordinary.Start(ref stateMachine);

    public void SetStateMachine(IAsyncStateMachine stateMachine)
    {
        if (_usesPooling)
            _pooled.SetStateMachine(stateMachine);
        else
            _ordinary.SetStateMachine(stateMachine);
    }

    public void SetResult()
    {
        if (_usesPooling)
            _pooled.SetResult();
        else
            _ordinary.SetResult();
    }

    public void SetException(Exception exception)
    {
        if (_usesPooling)
            _pooled.SetException(exception);
        else
            _ordinary.SetException(exception);
    }

    public void AwaitOnCompleted<TAwaiter, TStateMachine>(
        ref TAwaiter awaiter, ref TStateMachine stateMachine)
        where TAwaiter : INotifyCompletion
        where TStateMachine : IAsyncStateMachine
    {
        if (CanPool<TStateMachine>())
            _pooled.AwaitOnCompleted(ref awaiter, ref stateMachine);
        else
            _ordinary.AwaitOnCompleted(ref awaiter, ref stateMachine);
    }

    public void AwaitUnsafeOnCompleted<TAwaiter, TStateMachine>(
        ref TAwaiter awaiter, ref TStateMachine stateMachine)
        where TAwaiter : ICriticalNotifyCompletion
        where TStateMachine : IAsyncStateMachine
    {
        if (CanPool<TStateMachine>())
            _pooled.AwaitUnsafeOnCompleted(ref awaiter, ref stateMachine);
        else
            _ordinary.AwaitUnsafeOnCompleted(ref awaiter, ref stateMachine);
    }

    private bool CanPool<TStateMachine>() =>
        // The closed state machine includes the request and codec type argument.
        // A pooled box in the runtime's thread-static cache could keep the ALC alive.
        _usesPooling || (_usesPooling = PoolEligibility<TStateMachine>.CanPool);

    // Only the Boolean is retained with the closed generic. Do not cache Type
    // instances or trigger the lookup for a synchronously completed call.
    private static class PoolEligibility<TStateMachine>
    {
        internal static readonly bool CanPool = !typeof(TStateMachine).IsCollectible;
    }
}
