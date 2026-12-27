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
    void PrepareFreshWireError(SharpLinkException error);
}


internal sealed class RpcRequestOperation<T> : IValueTaskSource<T>, IRpcOperation, IThreadPoolWorkItem
{
    // The low word is the source version. Claims and releases must agree on
    // that same rental, even if the result is polled before notification.
    private const int Registered = 1 << 16;
    private const int NotificationHeld = 1 << 17;
    private const int UnsafeReady = 1 << 18;
    private const int Published = 1 << 19;
    private const int ResultClaimed = 1 << 20;
    private const int ResultRead = 1 << 21;

    private int _rental;
    private ManualResetValueTaskSourceCore<T> _core;
    private Action<object?>? _continuation;
    private object? _continuationState;
    private IRpcCodec<T>? _codec;
    private T? _response;
    private bool _hasResponsePayload;
    private bool _responseNullable;
    private SharpLinkClient? _logicalOwner;
    private SharpLinkException? _wireError;

    private readonly Action<RpcRequestOperation<T>> _returnAction;

    internal Action<IThreadPoolWorkItem>? EnqueueForTests { get; set; }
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
        if (_core.GetStatus(token) == ValueTaskSourceStatus.Pending)
            throw new InvalidOperationException("The RPC request has not completed.");

        var prior = Claim(token, ResultClaimed, ResultClaimed);
        try
        {
            if (_wireError is { } error)
                throw error;
            return _core.GetResult(token);
        }
        finally
        {
            // ResultClaimed bars new registrations. In the usual await path
            // both the publisher and the notification have already detached.
            if ((prior & (NotificationHeld | Published)) == Published)
                ReturnToPool();
            else if ((Interlocked.Or(ref _rental, ResultRead) & (NotificationHeld | Published)) == Published)
                ReturnToPool();
        }
    }

    private int Claim(short token, int reject, int flags)
    {
        var version = unchecked((ushort)token);
        var prior = Volatile.Read(ref _rental);
        while (true)
        {
            if ((prior & (ushort.MaxValue | reject)) != version)
                throw new InvalidOperationException("Invalid operation token or duplicate observation.");
            var observed = Interlocked.CompareExchange(ref _rental, prior | flags, prior);
            if (observed == prior)
                return prior;
            prior = observed;
        }
    }

    public ValueTaskSourceStatus GetStatus(short token)
    {
        var status = _core.GetStatus(token);
        return status == ValueTaskSourceStatus.Succeeded && _wireError is not null
            ? ValueTaskSourceStatus.Faulted : status;
    }

    public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
    {
        ArgumentNullException.ThrowIfNull(continuation);
        Claim(token, Registered | ResultClaimed, Registered | NotificationHeld);

        if (flags != ValueTaskSourceOnCompletedFlags.None)
        {
            // The core captures the callback independently. A context can
            // consume the result reentrantly before registration returns.
            try { _core.OnCompleted(continuation, state, token, flags); }
            finally { ReleaseNotification(); }
            return;
        }

        _continuation = continuation;
        _continuationState = state;
        BeforeUnsafeRegisterCasForTests?.Invoke();
        // Whichever side publishes the second bit queues this work item.
        if ((Interlocked.Or(ref _rental, UnsafeReady) & Published) != 0)
            EnqueueUnsafeContinuation();
    }

    private void ReleaseNotification()
    {
        var prior = Interlocked.And(ref _rental, ~NotificationHeld);
        if ((prior & (ResultRead | Published)) == (ResultRead | Published))
            ReturnToPool();
    }

    private void EnqueueUnsafeContinuation()
    {
        if (EnqueueForTests is { } enqueue)
            enqueue(this);
        else
            ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: true);
    }

    void IThreadPoolWorkItem.Execute()
    {
        // Clear before invoking: the continuation may consume and return this
        // operation to the pool synchronously.
        var continuation = _continuation!;
        var state = _continuationState;
        _continuation = null;
        _continuationState = null;
        ReleaseNotification();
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

    // Only the pending slot's terminal winner may stage a fresh wire error.
    // The normal drain still owns cleanup and calls SetError to publish it.
    void IRpcOperation.PrepareFreshWireError(SharpLinkException error) => _wireError = error;

    public void SetError(Exception ex)
    {
        ReleaseCompletionOwners();
        // Signal a never-thrown private error without capturing an empty dispatch
        // state. Other errors still require SetException to preserve the original.
        if (_wireError is not null && ReferenceEquals(ex, _wireError))
            CompleteCore(hasResult: true, default, null);
        else
        {
            _wireError = null;
            CompleteCore(hasResult: false, default, ex);
        }
    }

    private void CompleteCore(bool hasResult, T? response, Exception? exception)
    {
        try
        {
            if (hasResult)
                _core.SetResult(response!);
            else
                _core.SetException(exception!);
            BeforeCompleteFinishForTests?.Invoke();
        }
        finally
        {
            // A custom context may execute a callback in Post and then throw.
            // After publication only the sender of a pending notification or
            // the owner of the last release may access this rental.
            var prior = Interlocked.Or(ref _rental, Published);
            if ((prior & UnsafeReady) != 0)
                EnqueueUnsafeContinuation();
            else if ((prior & (ResultRead | NotificationHeld)) == ResultRead)
                ReturnToPool();
        }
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
        _core.RunContinuationsAsynchronously = true;
        // Clear the continuation and its state before this operation enters the
        // process-wide generic pool. A continuation can close over request types
        // from a collectible AssemblyLoadContext even when T itself is static.
        _core.Reset();
        _wireError = null;
        Volatile.Write(ref _rental, unchecked((ushort)_core.Version));
        _returnAction(this);
    }

}
