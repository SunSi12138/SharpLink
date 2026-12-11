using SharpLink.Abstractions;
using SharpLink.Sdk;

namespace SharpLink.DynamicPlugin;

[RpcService(Lifetime = SharpLinkServiceLifetime.Call)]
public sealed class RuntimeCooperativePayloadProbe : IRuntimeCooperativePayloadProbe, IAsyncDisposable
{
    private static readonly TaskCompletionSource HandlerGate = NewSignal();
    private static readonly TaskCompletionSource DisposalGate = NewSignal();
    private static readonly TaskCompletionSource HandlerSignal = NewSignal();
    private static readonly TaskCompletionSource DisposalSignal = NewSignal();
    private static int _disposed;
    private SharpLinkCallContextSnapshot? _context;

    public static Task HandlerEntered => HandlerSignal.Task;
    public static Task DisposalEntered => DisposalSignal.Task;
    public static int Disposed => Volatile.Read(ref _disposed);
    public static CancellationToken Token { get; private set; }
    public static void ReleaseHandler() => HandlerGate.TrySetResult();
    public static void ReleaseDisposal() => DisposalGate.TrySetResult();

    public async ValueTask<CooperativePayload> ProduceAsync(bool inline, CancellationToken cancellationToken)
    {
        _context = SharpLinkCallContext.Current ?? throw new InvalidOperationException("Missing handler call context.");
        Token = cancellationToken;
        HandlerSignal.TrySetResult();
        if (!inline) await HandlerGate.Task.ConfigureAwait(false);
        if (!ReferenceEquals(_context, SharpLinkCallContext.Current))
            throw new InvalidOperationException("Handler lost its original context.");
        return new(17);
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
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
