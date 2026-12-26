using System.Threading.Tasks.Sources;

namespace SharpLink.Runtime;

/// <summary>
/// Reusable single-consumer physical flush completion for <see cref="RpcSession.SendPacketAsync"/>.
/// Joins two owners (the send pump and the caller); returns to its bounded owner pool only after
/// both physical completion and caller consumption have finished.
/// </summary>
internal sealed class PooledFlushCompletion : IFrameFlushCompletion, IValueTaskSource
{
    private readonly Lock _gate = new();
    private readonly RpcSession _owner;
    private ManualResetValueTaskSourceCore<bool> _core = new()
    {
        RunContinuationsAsynchronously = true
    };
    private CancellationTokenRegistration _registration;
    private bool _settled;
    private bool _emissionObserved;
    private bool _resultConsumed;
    private bool _retired;

    internal Action? BeforeCancelGateForTests { get; set; }
    internal bool IsRetiredForTests
    {
        get
        {
            lock (_gate)
                return _retired;
        }
    }

    internal PooledFlushCompletion(RpcSession owner) => _owner = owner;

    internal ValueTask WaitAsync(CancellationToken cancellationToken)
    {
        if (cancellationToken.CanBeCanceled && !Volatile.Read(ref _settled))
        {
            var registration = cancellationToken.UnsafeRegister(
                static (state, token) => ((PooledFlushCompletion)state!).Cancel(token), this);
            lock (_gate)
            {
                if (!_settled)
                {
                    _registration = registration;
                    return new ValueTask(this, _core.Version);
                }
            }
            if (!registration.Unregister())
            {
                lock (_gate)
                    _retired = true;
            }
        }
        return new ValueTask(this, _core.Version);
    }

    internal void AbandonUnaccepted()
    {
        bool shouldReturn;
        lock (_gate)
        {
            _emissionObserved = true;
            _resultConsumed = true;
            Volatile.Write(ref _settled, true);
            shouldReturn = !_retired;
        }
        if (shouldReturn)
            ResetAndReturn();
    }

    void IFrameFlushCompletion.Complete(Exception? exception)
    {
        CancellationTokenRegistration registration = default;
        var shouldPublish = false;
        var shouldReturn = false;
        lock (_gate)
        {
            _emissionObserved = true;
            if (!_settled)
            {
                Volatile.Write(ref _settled, true);
                registration = _registration;
                _registration = default;
                shouldPublish = true;
            }
            else if (_resultConsumed && !_retired)
            {
                shouldReturn = true;
            }
        }

        if (shouldPublish)
        {
            // Unregister() does not wait for an already-started Cancel callback.
            // If a callback may still be in flight, retire this completion instead
            // of returning it to the pool so it can never cancel a future lease.
            if (registration != default && !registration.Unregister())
            {
                lock (_gate)
                    _retired = true;
            }
            if (exception is null)
                _core.SetResult(true);
            else
                _core.SetException(exception);
            return;
        }

        if (shouldReturn)
            ResetAndReturn();
    }

    private void Cancel(CancellationToken token)
    {
        BeforeCancelGateForTests?.Invoke();
        CancellationTokenRegistration registration;
        lock (_gate)
        {
            _retired = true;
            if (_settled)
                return;
            Volatile.Write(ref _settled, true);
            registration = _registration;
            _registration = default;
        }

        registration.Unregister();
        _core.SetException(new TaskCanceledException(null, null, token));
    }

    ValueTaskSourceStatus IValueTaskSource.GetStatus(short token) => _core.GetStatus(token);

    void IValueTaskSource.OnCompleted(
        Action<object?> continuation,
        object? state,
        short token,
        ValueTaskSourceOnCompletedFlags flags)
        => _core.OnCompleted(continuation, state, token, flags);

    void IValueTaskSource.GetResult(short token)
    {
        try
        {
            _ = _core.GetResult(token);
        }
        finally
        {
            bool shouldReturn;
            lock (_gate)
            {
                _resultConsumed = true;
                shouldReturn = _emissionObserved && !_retired;
            }
            if (shouldReturn)
                ResetAndReturn();
        }
    }

    private void ResetAndReturn()
    {
        _core.Reset();
        _registration = default;
        Volatile.Write(ref _settled, false);
        _emissionObserved = false;
        _resultConsumed = false;
        _owner.ReturnFlushCompletion(this);
    }
}

internal sealed partial class RpcSession
{
    private const int FlushCompletionOverflowPoolSize = 15;
    private PooledFlushCompletion? _cachedFlushCompletion;
    private PooledFlushCompletion?[]? _flushCompletionPool;

    private async ValueTask AwaitSendPacketAfterEnqueueAsync(
        ValueTask<SendEnqueueResult> enqueueTask,
        PooledFlushCompletion? flushCompletion,
        CancellationToken ct)
    {
        SendEnqueueResult result;
        try
        {
            result = await enqueueTask.ConfigureAwait(false);
        }
        catch
        {
            flushCompletion?.AbandonUnaccepted();
            throw;
        }

        if (result != SendEnqueueResult.Accepted)
        {
            flushCompletion?.AbandonUnaccepted();
            throw CreateSendEnqueueFailure(result);
        }

        if (flushCompletion is not null)
            await flushCompletion.WaitAsync(ct).ConfigureAwait(false);
    }

    private PooledFlushCompletion RentFlushCompletion()
    {
        var cached = Interlocked.Exchange(ref _cachedFlushCompletion, null);
        if (cached is not null)
            return cached;

        var pool = Volatile.Read(ref _flushCompletionPool);
        if (pool is not null)
        {
            for (var i = 0; i < pool.Length; i++)
            {
                ref var slot = ref pool[i];
                if (Volatile.Read(ref slot) is not null &&
                    Interlocked.Exchange(ref slot, null) is { } pooled)
                {
                    return pooled;
                }
            }
        }

        return new PooledFlushCompletion(this);
    }

    internal void ReturnFlushCompletion(PooledFlushCompletion completion)
    {
        if (Volatile.Read(ref _terminal) is not null)
            return;

        if (Volatile.Read(ref _cachedFlushCompletion) is null &&
            Interlocked.CompareExchange(ref _cachedFlushCompletion, completion, null) is null)
        {
            return;
        }

        var pool = Volatile.Read(ref _flushCompletionPool);
        if (pool is null)
        {
            var created = new PooledFlushCompletion?[FlushCompletionOverflowPoolSize];
            pool = Interlocked.CompareExchange(ref _flushCompletionPool, created, null) ?? created;
        }

        for (var i = 0; i < pool.Length; i++)
        {
            ref var slot = ref pool[i];
            if (Volatile.Read(ref slot) is null &&
                Interlocked.CompareExchange(ref slot, completion, null) is null)
            {
                return;
            }
        }
    }

    private void ClearFlushCompletionPool()
    {
        Volatile.Write(ref _cachedFlushCompletion, null);
        Volatile.Write(ref _flushCompletionPool, null);
    }
}
