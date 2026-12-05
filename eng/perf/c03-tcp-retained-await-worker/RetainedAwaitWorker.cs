using System;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;

namespace C03RetainedAwaitEvidence;

// Mechanism-only prototype: one already-issued physical read per request.
// No reflection, no socket shutdown, no prefetch and no per-request Task.
// The future PipeReader integration must own cancellation and buffer lifetime.
internal sealed class RetainedAwaitWorker : IAsyncDisposable
{
    private readonly RequestSignal _request = new();
    private readonly ResultSlot _result = new();
    private readonly Task _worker;
    private readonly Action _release;
    private ValueTask<int> _operation;
    // 0 idle, 1 owns an operation, 2 stopped. Single producer/consumer.
    private int _state;

    internal RetainedAwaitWorker()
    {
        _release = Release;
        // A permanent task must not retain the caller's ambient context.
        // Queue exactly once per worker, never once per physical read.
        if (ExecutionContext.IsFlowSuppressed())
            _worker = Task.Run(RunAsync);
        else
        {
            using var flow = ExecutionContext.SuppressFlow();
            _worker = Task.Run(RunAsync);
        }
    }

    internal Task Lifetime => _worker;

    internal ValueTask<int> Submit(ValueTask<int> operation)
    {
        if (Interlocked.CompareExchange(ref _state, 1, 0) != 0)
            throw new InvalidOperationException("Worker must be idle before submitting.");
        var result = _result.Arm(_release);
        _operation = operation;
        _request.Publish(true);
        // Completion and even a new request can have happened inline.
        // Do not touch per-generation state here.
        return result;
    }

    private void Release() => Volatile.Write(ref _state, 0);

    private async Task RunAsync()
    {
        while (await _request.WaitAsync().ConfigureAwait(false))
        {
            var operation = _operation;
            _operation = default;
            int value = 0;
            Exception? failure = null;
            try
            {
                // The actual compiler-generated await is essential. The
                // runtime passes its native state-machine box to the source.
                value = await operation.ConfigureAwait(false);
            }
            catch (Exception error)
            {
                failure = error;
            }
            operation = default;
            _result.Publish(value, failure);
            // A consumer may submit before we reach the next wait. The
            // request signal keeps that demand until this loop consumes it.
        }
    }

    public ValueTask DisposeAsync()
    {
        var previous = Interlocked.CompareExchange(ref _state, 2, 0);
        if (previous == 1)
            throw new InvalidOperationException("Consume the physical operation before stopping.");
        if (previous == 0)
            _request.Publish(false);
        return new ValueTask(_worker);
    }

    private sealed class RequestSignal : IValueTaskSource<bool>
    {
        private ManualResetValueTaskSourceCore<bool> _core;

        internal ValueTask<bool> WaitAsync() => new(this, _core.Version);
        internal void Publish(bool work) => _core.SetResult(work);

        bool IValueTaskSource<bool>.GetResult(short token)
        {
            var result = _core.GetResult(token);
            // No next publish until the current result has been consumed.
            _core.Reset();
            return result;
        }

        ValueTaskSourceStatus IValueTaskSource<bool>.GetStatus(short token) => _core.GetStatus(token);

        void IValueTaskSource<bool>.OnCompleted(Action<object?> continuation, object? state,
            short token, ValueTaskSourceOnCompletedFlags flags) =>
            _core.OnCompleted(continuation, state, token, flags);
    }
}

// Result source is shared by both mechanisms. It does not participate in the
// exact socket registration measurement. Consumers must await once.
internal sealed class ResultSlot : IValueTaskSource<int>
{
    private ManualResetValueTaskSourceCore<int> _core;
    private Action? _release;

    internal ValueTask<int> Arm(Action release)
    {
        _core.Reset();
        _release = release;
        return new(this, _core.Version);
    }

    internal void Publish(int value, Exception? failure)
    {
        if (failure is null)
            _core.SetResult(value);
        else
            _core.SetException(failure);
    }

    int IValueTaskSource<int>.GetResult(short token)
    {
        if (_core.GetStatus(token) == ValueTaskSourceStatus.Pending)
            throw new InvalidOperationException("Result not ready.");
        var release = _release ?? throw new InvalidOperationException("Result already consumed.");
        _release = null;
        try { return _core.GetResult(token); }
        finally { release(); }
    }

    ValueTaskSourceStatus IValueTaskSource<int>.GetStatus(short token) => _core.GetStatus(token);

    void IValueTaskSource<int>.OnCompleted(Action<object?> continuation, object? state,
        short token, ValueTaskSourceOnCompletedFlags flags) =>
        _core.OnCompleted(continuation, state, token, flags);
}

// Frozen mechanism control: same manual Action registration as V1/V2.
internal sealed class ManualAwaitWorker
{
    private readonly ResultSlot _result = new();
    private readonly Action _resume;
    private readonly Action _release;
    private ConfiguredValueTaskAwaitable<int>.ConfiguredValueTaskAwaiter _awaiter;
    private int _active;

    internal ManualAwaitWorker()
    {
        _resume = Resume;
        _release = Release;
    }

    internal ValueTask<int> Submit(ValueTask<int> operation)
    {
        if (Interlocked.Exchange(ref _active, 1) != 0)
            throw new InvalidOperationException("Manual worker already owns an operation.");
        var pending = _result.Arm(_release);
        _awaiter = operation.ConfigureAwait(false).GetAwaiter();
        if (_awaiter.IsCompleted)
            Resume();
        else
            _awaiter.UnsafeOnCompleted(_resume);
        return pending;
    }

    private void Release() => Volatile.Write(ref _active, 0);

    private void Resume()
    {
        var awaiter = _awaiter;
        _awaiter = default;
        int value = 0;
        Exception? failure = null;
        try { value = awaiter.GetResult(); }
        catch (Exception error) { failure = error; }
        _result.Publish(value, failure);
    }
}
