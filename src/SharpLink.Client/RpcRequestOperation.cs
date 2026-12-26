using System.Threading.Tasks.Sources;

namespace SharpLink.Client;

// 2. 为了在 RingBuffer 数组中存不同 T 的 Operation，需要一个非泛型接口
internal interface IRpcOperation
{
    // 在 IO 线程被调用
    public long Id { get; }
    Exception? TryDeserializeResponse(ref ReadOnlySequence<byte> payload);
    void CompleteResponse(Exception? exception);
    void SetError(Exception ex);
}


internal sealed class RpcRequestOperation<T> : IValueTaskSource<T>, IRpcOperation, IThreadPoolWorkItem
{
    private const int DispatchPending = 0;
    private const int DispatchUnsafeWaiting = 1;
    private const int DispatchCompleted = 2;
    private const int DispatchCoreManaged = 3;
    private const int DispatchCompleting = 4;
    private const int DispatchCompletingWithUnsafeWaiter = 5;

    private ManualResetValueTaskSourceCore<T> _core;
    private Action<object?>? _continuation;
    private object? _continuationState;
    private int _dispatchState;
    // A short version is available once per rental. The claimed sentinel cannot alias a version.
    private int _availableContinuationToken;
    private IRpcCodec<T>? _codec;
    private T? _response;
    private bool _hasResponsePayload;
    private bool _responseNullable;
    private SharpLinkClient? _logicalOwner;

    private readonly Action<RpcRequestOperation<T>> _returnAction;

    internal Action? BeforeUnsafeRegisterCasForTests { get; set; }
    internal Action? BeforeCompleteFinishForTests { get; set; }

    public RpcRequestOperation(Action<RpcRequestOperation<T>> returnAction)
    {
        _returnAction = returnAction;
        _core.RunContinuationsAsynchronously = true;
    }

    public long Id { get; private set; }
    public void Initialize(long id, IRpcCodecProvider codecProvider)
    {
        ArgumentNullException.ThrowIfNull(codecProvider);
        Initialize(id, codecProvider.GetCodec<T>());
    }

    public void Initialize(
        long id,
        IRpcCodec<T> codec,
        bool hasResponsePayload = true,
        bool responseNullable = false)
    {
        ArgumentNullException.ThrowIfNull(codec);
        Id = id;
        _codec = codec;
        _hasResponsePayload = hasResponsePayload;
        _responseNullable = responseNullable;
    }
    // 【新增】发送失败时的手动归还
    public void ReturnError() => ReturnToPool();

    public T GetResult(short token)
    {
        // Validate before taking responsibility for the operation's return to the pool.
        if (_core.GetStatus(token) == ValueTaskSourceStatus.Pending)
            throw new InvalidOperationException("The RPC request has not completed.");
        try
        {
            return _core.GetResult(token);
        }
        finally
        {
            // Ensure CompleteCore finishes its terminal _dispatchState transition before pooling.
            if (Volatile.Read(ref _dispatchState) == DispatchCompleting)
            {
                var spinner = new SpinWait();
                while (Volatile.Read(ref _dispatchState) == DispatchCompleting)
                    spinner.SpinOnce();
            }
            ReturnToPool();
        }
    }
    public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);
    public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
    {
        ArgumentNullException.ThrowIfNull(continuation);
        // Claim both registration paths before publishing any state. Keep the claim even
        // after dispatch, until GetResult resets the core for the next consumer.
        if (Interlocked.CompareExchange(ref _availableContinuationToken, int.MinValue, token) != token)
            throw new InvalidOperationException("Invalid operation token or duplicate continuation.");

        if (flags != ValueTaskSourceOnCompletedFlags.None)
        {
            RegisterCoreManagedContinuation(continuation, state, token, flags);
            return;
        }

        _continuation = continuation;
        _continuationState = state;
        BeforeUnsafeRegisterCasForTests?.Invoke();

        var previous = Interlocked.CompareExchange(ref _dispatchState, DispatchUnsafeWaiting, DispatchPending);
        if (previous == DispatchPending)
            return;

        if (previous == DispatchCompleted)
        {
            ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: true);
            return;
        }

        if (previous == DispatchCompleting)
        {
            // CompleteCore is inside _core.SetResult/SetException right now. Hand off queueing
            // via CAS so whichever side finishes second queues 'this' strictly once (1 hop).
            if (Interlocked.CompareExchange(
                    ref _dispatchState, DispatchCompletingWithUnsafeWaiter, DispatchCompleting) == DispatchCompleting)
            {
                return;
            }

            if (Volatile.Read(ref _dispatchState) == DispatchCompleted)
            {
                ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: true);
                return;
            }
        }

        throw new InvalidOperationException("Multiple continuations cannot be registered on the same operation.");
    }

    private void RegisterCoreManagedContinuation(
        Action<object?> continuation,
        object? state,
        short token,
        ValueTaskSourceOnCompletedFlags flags)
    {
        var spinner = new SpinWait();
        while (true)
        {
            var previous = Interlocked.CompareExchange(ref _dispatchState, DispatchCoreManaged, DispatchPending);
            if (previous is DispatchPending or DispatchCompleted)
            {
                _core.OnCompleted(continuation, state, token, flags);
                return;
            }

            if (previous == DispatchCompleting)
            {
                spinner.SpinOnce();
                continue;
            }

            throw new InvalidOperationException("Multiple continuations cannot be registered on the same operation.");
        }
    }

    void IThreadPoolWorkItem.Execute()
    {
        // Clear before invoking: the continuation may consume and return this
        // operation to the pool synchronously.
        var continuation = _continuation!;
        var state = _continuationState;
        _continuation = null;
        _continuationState = null;
        continuation(state);
    }

    public Exception? TryDeserializeResponse(ref ReadOnlySequence<byte> payload)
    {
        try
        {
            if (!_hasResponsePayload)
            {
                if (!payload.IsEmpty)
                {
                    return new SharpLinkException(
                        SharpLinkErrorCode.DataLoss,
                        "A payload-less RPC response contains unexpected bytes.");
                }
                _response = default;
                return null;
            }
            // 【IO线程反序列化】
            // 此时 payload 有效，直接转为 T 对象，不拷贝 bytes
            _response = (_codec ?? throw new InvalidOperationException("Request operation has no response codec."))
                .Deserialize(payload);
            if (!_responseNullable && default(T) is null && _response is null)
            {
                return new SharpLinkException(
                    SharpLinkErrorCode.DataLoss,
                    "A non-nullable RPC response was null.");
            }
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    public void CompleteResponse(Exception? exception)
    {
        var response = _response;
        ReleaseCompletionOwners();
        CompleteCore(hasResult: exception is null, response, exception);
    }

    public void SetError(Exception ex)
    {
        ReleaseCompletionOwners();
        CompleteCore(hasResult: false, default, ex);
    }

    private void CompleteCore(bool hasResult, T? response, Exception? exception)
    {
        var previous = Interlocked.CompareExchange(ref _dispatchState, DispatchCompleting, DispatchPending);
        if (previous == DispatchCoreManaged)
        {
            // _core owns continuation dispatch; never touch fields after SetResult/SetException
            // because the continuation may consume and return this operation immediately.
            if (hasResult)
                _core.SetResult(response!);
            else
                _core.SetException(exception!);
            return;
        }

        if (hasResult)
            _core.SetResult(response!);
        else
            _core.SetException(exception!);

        if (previous == DispatchUnsafeWaiting)
        {
            Volatile.Write(ref _dispatchState, DispatchCompleted);
            ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: true);
            return;
        }

        BeforeCompleteFinishForTests?.Invoke();
        if (Interlocked.Exchange(ref _dispatchState, DispatchCompleted) == DispatchCompletingWithUnsafeWaiter)
            ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: true);
    }
    public ValueTask<T> AsValueTask() => new(this, _core.Version);

    // Set before the pending table publishes the operation. Only its terminal winner
    // can clear the owner; the application cannot consume the result before that.
    internal void SetLogicalOwner(SharpLinkClient? owner) => _logicalOwner = owner;

    private void ReleaseCompletionOwners()
    {
        var owner = _logicalOwner;
        if (owner is null)
            return;
        // Results may remain unobserved; retain the result, not its original codec or client.
        _codec = null;
        _response = default;
        _logicalOwner = null;
        owner.ReleaseDirectLogicalInvocation();
    }

    private void ReturnToPool()
    {
        _codec = null;
        _response = default;
        _hasResponsePayload = false;
        _responseNullable = false;
        _logicalOwner = null;
        _continuation = null;
        _continuationState = null;
        Volatile.Write(ref _dispatchState, DispatchPending);
        _core.RunContinuationsAsynchronously = true;
        // Clear the continuation and its state before this operation enters the
        // process-wide generic pool. A continuation can close over request types
        // from a collectible AssemblyLoadContext even when T itself is static.
        _core.Reset();
        Volatile.Write(ref _availableContinuationToken, _core.Version);
        _returnAction(this);
    }

}
