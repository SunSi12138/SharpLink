using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading.Tasks.Sources;

namespace SharpLink.Abstractions;

// The signal owns the value, continuation and version. Store a fault's original
// dispatch state separately: SetException would recapture a possibly reused
// exception at each hop. Only public consumption restores and throws that state.
internal struct UnaryResultCore<T>
{
    private ManualResetValueTaskSourceCore<T> _signal;
    private ExceptionDispatchInfo? _failure;
    private object? _registrationState;

    internal short Version => _signal.Version;

    internal void SetResult(T result) => _signal.SetResult(result);

    // Registration and failure can arrive in either order. The second arrival
    // offers the input exactly once, before either side can run the continuation.
    // BindFailure only compares the callback and pending receipt. Never signal
    // or invoke user callbacks while holding the owner's gate.
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal void SetFailure(ExceptionDispatchInfo failure, Lock gate, IUnaryResultSource<T> owner)
    {
        lock (gate)
        {
            _failure = failure;
            if (_registrationState is not null)
                UnaryFailureInput<T>.Offer(_registrationState, owner, Version);
        }
        _signal.SetResult(default!);
    }

    internal void RegisterUnderGate(object? state, IUnaryResultSource<T> owner)
    {
        _registrationState = state;
        if (_failure is not null)
            UnaryFailureInput<T>.Offer(state, owner, Version);
    }

    internal ValueTaskSourceStatus GetStatus(short token)
    {
        var status = _signal.GetStatus(token);
        if (status != ValueTaskSourceStatus.Succeeded || _failure is not { } failure)
            return status;
        return failure.SourceException is OperationCanceledException
            ? ValueTaskSourceStatus.Canceled : ValueTaskSourceStatus.Faulted;
    }

    internal void ClaimUnderGate(short token, ref bool claimed)
    {
        if (claimed || _signal.GetStatus(token) == ValueTaskSourceStatus.Pending)
            throw new InvalidOperationException("The Unary result cannot be consumed.");
        claimed = true;
    }

    internal T GetResult(short token)
    {
        var result = _signal.GetResult(token);
        _failure?.Throw();
        return result;
    }

    internal ExceptionDispatchInfo ClaimFailureUnderGate(short token, ref bool claimed)
    {
        var failure = _failure ?? throw new InvalidOperationException("No Unary failure to consume.");
        ClaimUnderGate(token, ref claimed);
        return failure;
    }

    internal void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        => _signal.OnCompleted(continuation, state, token, flags);

    internal void Reset()
    {
        _signal.Reset();
        _failure = null;
        _registrationState = null;
    }
}
