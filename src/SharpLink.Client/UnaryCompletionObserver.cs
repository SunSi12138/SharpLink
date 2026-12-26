using System.Threading.Tasks.Sources;

namespace SharpLink.Client;

// Only closed, non-collectible shapes may enter this cross-thread pool.
internal interface IUnaryCompletion<T>
{
    ValueTask<T> Complete(ValueTask<T> invocation);
}

internal readonly struct UnaryCompletionObserver<T>(SharpLinkTelemetry.CallScope scope) : IUnaryCompletion<T>
{
    internal static ValueTask<T> Observe(ValueTask<T> invocation, SharpLinkTelemetry.CallScope scope,
        SharpLinkClient logicalOwner)
        => invocation.IsCompleted
            ? ConsumeAsync(invocation, scope, logicalOwner)
            : UnaryCompletionSource<T, UnaryCompletionObserver<T>>.Attach(invocation, new(scope), logicalOwner);

    internal static ValueTask<T> ObserveLogical(ValueTask<T> invocation, SharpLinkClient logicalOwner,
        bool consumeCompleted)
    {
        if (!invocation.IsCompleted)
            return UnaryCompletionSource<T, UnaryCompletionObserver<T>>.Attach(invocation, default, logicalOwner);
        if (consumeCompleted)
            return ConsumeAsync(invocation, default, logicalOwner);
        logicalOwner.ReleaseDirectLogicalInvocation();
        return invocation;
    }

    private static async ValueTask<T> ConsumeAsync(ValueTask<T> invocation, SharpLinkTelemetry.CallScope scope,
        SharpLinkClient logicalOwner)
    {
        try
        {
            var result = await invocation.ConfigureAwait(false);
            scope.Complete();
            return result;
        }
        catch (Exception exception)
        {
            scope.Complete(exception);
            throw;
        }
        finally { logicalOwner.ReleaseDirectLogicalInvocation(); }
    }

    public ValueTask<T> Complete(ValueTask<T> invocation)
    {
        var observed = scope;
        T response;
        try { response = invocation.GetAwaiter().GetResult(); }
        catch (Exception exception)
        {
            observed.Complete(exception);
            throw;
        }
        observed.Complete();
        return ValueTask.FromResult(response);
    }
}

// One private observer consumes both the first operation and any retry loop. Release the
// logical invocation at publication even when the public result is never consumed.
internal sealed class UnaryCompletionSource<T, TCompletion> : IValueTaskSource<T>
    where TCompletion : struct, IUnaryCompletion<T>
{
    private const int Capacity = 32;
    private static readonly UnaryCompletionSource<T, TCompletion>?[] Pool = new UnaryCompletionSource<T, TCompletion>?[Capacity];
    private static readonly ContextCallback CompleteInContext = static state =>
        ((UnaryCompletionSource<T, TCompletion>)state!).Complete();

    private readonly Lock _gate = new();
    private readonly Action _resume;
    private readonly Action _finishRetry;
    private ManualResetValueTaskSourceCore<T> _core;
    private ValueTask<T> _invocation;
    private TCompletion _completion;
    private ExecutionContext? _context;
    private SharpLinkClient? _logicalOwner;
    private int _attached;
    private int _references;
    private bool _claimed;
    private bool _registered;

    private UnaryCompletionSource()
    {
        _resume = Resume;
        _finishRetry = FinishRetry;
    }

    internal static ValueTask<T> Attach(ValueTask<T> invocation, TCompletion completion, SharpLinkClient? logicalOwner)
    {
        var source = Rent();
        var version = source._core.Version;
        source._references = 2; // Producer and consumer. Registration borrows another reference.
        source._invocation = invocation;
        source._completion = completion;
        source._logicalOwner = logicalOwner;
        source._context = ExecutionContext.Capture();
        source._attached = 1;
        try
        {
            invocation.ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(source._resume);
        }
        catch
        {
            // A custom source can resume inline or concurrently before throwing. Only the winner
            // may consume the operation or unwind the launch. Discard a failed registration.
            if (Interlocked.Exchange(ref source._attached, 0) != 0)
            {
                source._invocation = default;
                source._completion = default;
                source._logicalOwner = null;
                source._context = null;
                throw;
            }
        }
        return new ValueTask<T>(source, version);
    }

    private void Resume()
    {
        if (Interlocked.Exchange(ref _attached, 0) == 0)
            return;
        var context = _context;
        _context = null;
        if (context is null)
        {
            // Suppressed flow leaves no launch context to restore. An inline source still
            // owns its ambient state, even when the completing thread also suppresses flow.
            var completion = new SuppressedFlowCompletion(this);
            AsyncValueTaskMethodBuilder.Create().Start(ref completion);
        }
        else
            ExecutionContext.Run(context, CompleteInContext, this);
    }

    private readonly struct SuppressedFlowCompletion(UnaryCompletionSource<T, TCompletion> source) : IAsyncStateMachine
    {
        public void MoveNext() => source.Complete();
        public void SetStateMachine(IAsyncStateMachine stateMachine) => throw new InvalidOperationException();
    }

    private void Complete()
    {
        var invocation = _invocation;
        var completion = _completion;
        _invocation = default;
        _completion = default;
        T result;
        try
        {
            var next = completion.Complete(invocation);
            // Only the framework retry loop can suspend here. It owns its own async context.
            if (!next.IsCompleted)
            {
                _invocation = next;
                next.ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(_finishRetry);
                return;
            }
            result = next.GetAwaiter().GetResult();
        }
        catch (Exception exception)
        {
            Publish(default!, exception);
            return;
        }
        Publish(result, null);
    }

    private void FinishRetry()
    {
        var retry = _invocation;
        _invocation = default;
        T result;
        try { result = retry.GetAwaiter().GetResult(); }
        catch (Exception exception)
        {
            Publish(default!, exception);
            return;
        }
        Publish(result, null);
    }

    private void Publish(T result, Exception? failure)
    {
        _invocation = default;
        _logicalOwner?.ReleaseDirectLogicalInvocation();
        _logicalOwner = null;
        try
        {
            if (failure is null) _core.SetResult(result);
            else _core.SetException(failure);
        }
        finally { Release(); }
    }

    public T GetResult(short token)
    {
        lock (_gate)
        {
            if (_claimed || _core.GetStatus(token) == ValueTaskSourceStatus.Pending)
                throw new InvalidOperationException("The Unary result cannot be consumed.");
            _claimed = true;
        }
        try { return _core.GetResult(token); }
        finally { Release(); }
    }

    public ValueTaskSourceStatus GetStatus(short token)
    {
        lock (_gate)
            return _core.GetStatus(token);
    }

    public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
    {
        ArgumentNullException.ThrowIfNull(continuation);
        lock (_gate)
        {
            if (token != _core.Version || _claimed || _registered)
                throw new InvalidOperationException("Invalid Unary token or duplicate continuation.");
            _registered = true;
            Interlocked.Increment(ref _references);
        }
        try { _core.OnCompleted(continuation, state, token, flags); }
        finally { Release(); }
    }

    private void Release()
    {
        if (Interlocked.Decrement(ref _references) != 0)
            return;
        // An inline consumer may have exited inside SetResult or OnCompleted.
        // Reset only after both have returned, and never issue a public token twice.
        lock (_gate)
        {
            var retire = _core.Version == -1;
            _core.Reset();
            if (retire)
                return;
            _claimed = _registered = false;
        }
        var home = Environment.CurrentManagedThreadId & (Capacity - 1);
        for (var offset = 0; offset < Capacity; offset++)
        {
            ref var slot = ref Pool[(home + offset) & (Capacity - 1)];
            if (Volatile.Read(ref slot) is null && Interlocked.CompareExchange(ref slot, this, null) is null)
                return;
        }
    }

    private static UnaryCompletionSource<T, TCompletion> Rent()
    {
        var home = Environment.CurrentManagedThreadId & (Capacity - 1);
        for (var offset = 0; offset < Capacity; offset++)
        {
            ref var slot = ref Pool[(home + offset) & (Capacity - 1)];
            var candidate = Volatile.Read(ref slot);
            if (candidate is not null && ReferenceEquals(Interlocked.CompareExchange(ref slot, null, candidate), candidate))
                return candidate;
        }
        return new();
    }
}
