using SharpLink.Abstractions;
using SharpLink.Sdk;

namespace SharpLink.DynamicPlugin;

[RpcService(Lifetime = SharpLinkServiceLifetime.Call)]
public sealed class RuntimeCallScopeProbe : IRuntimeCallScopeProbe, IAsyncDisposable
{
    private static TaskCompletionSource HandlerGate = NewSignal();
    private static TaskCompletionSource DisposalGate = NewSignal();
    private static TaskCompletionSource HandlerSignal = NewSignal();
    private static TaskCompletionSource DisposalSignal = NewSignal();
    private static int _disposed;
    private static bool _fault;
    private SharpLinkCallContextSnapshot? _context;

    public static void Reset()
    {
        HandlerGate = NewSignal();
        DisposalGate = NewSignal();
        HandlerSignal = NewSignal();
        DisposalSignal = NewSignal();
        Volatile.Write(ref _disposed, 0);
        _fault = false;
    }

    public static void ResetFault()
    {
        Reset();
        _fault = true;
    }

    public static Task HandlerEntered => HandlerSignal.Task;
    public static Task DisposalEntered => DisposalSignal.Task;
    public static int Disposed => Volatile.Read(ref _disposed);
    public static void ReleaseHandler() => HandlerGate.TrySetResult();
    public static void ReleaseDisposal() => DisposalGate.TrySetResult();

    public async ValueTask<int> JoinAsync()
    {
        _context = SharpLinkCallContext.Current ?? throw new InvalidOperationException("Missing handler call context.");
        HandlerSignal.TrySetResult();
        await HandlerGate.Task.ConfigureAwait(false);
        if (!ReferenceEquals(_context, SharpLinkCallContext.Current))
            throw new InvalidOperationException("Handler lost its original context.");
        if (_fault) throw new InvalidOperationException("validation handler fault");
        return 17;
    }

    public async ValueTask DisposeAsync()
    {
        var context = _context;
        if (context is null)
            return;
        DisposalSignal.TrySetResult();
        await DisposalGate.Task.ConfigureAwait(false);
        if (!ReferenceEquals(context, SharpLinkCallContext.Current))
            throw new InvalidOperationException("DI cleanup lost its original context.");
        Interlocked.Increment(ref _disposed);
        if (_fault) throw new InvalidOperationException("validation disposal fault");
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
