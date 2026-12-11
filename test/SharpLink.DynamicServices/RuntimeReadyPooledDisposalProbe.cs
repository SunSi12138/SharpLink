using System.Diagnostics;
using System.Threading.Tasks.Sources;
using SharpLink.Abstractions;
using SharpLink.Sdk;

namespace SharpLink.DynamicPlugin;

[RpcService(Lifetime = SharpLinkServiceLifetime.Call)]
public sealed class RuntimeReadyPooledDisposalProbe : IRuntimeReadyPooledDisposalProbe, IAsyncDisposable
{
    private static readonly TaskCompletionSource HandlerGate = Signal();
    private static readonly TaskCompletionSource HandlerSignal = Signal();
    private static readonly TaskCompletionSource DisposeSignal = Signal();
    private static readonly CountedDisposal Disposal = new();
    public static readonly Exception ExpectedFailure = new InvalidOperationException("ready-provider-failure-object");
    public static bool Fault { get; set; }
    public static Task HandlerEntered => HandlerSignal.Task;
    public static Task DisposalEntered => DisposeSignal.Task;
    public static int DisposalGets;
    public static int DisposalBegins;
    public static bool WasSampled { get; private set; }
    public static CancellationToken Token { get; private set; }
    private SharpLinkCallContextSnapshot? _handlerContext;

    public static void ReleaseHandler() => HandlerGate.TrySetResult();
    public static void ReleaseDisposal() => Disposal.Complete();

    public async ValueTask AcknowledgeAsync(CancellationToken cancellationToken)
    {
        Begin(cancellationToken, SharpLinkCallContext.Current);
        await HandlerGate.Task.ConfigureAwait(false);
    }

    public async ValueTask<int> PayloadAsync(CancellationToken cancellationToken)
    {
        Begin(cancellationToken, SharpLinkCallContext.Current);
        await HandlerGate.Task.ConfigureAwait(false);
        return 17;
    }

    private void Begin(CancellationToken cancellationToken, SharpLinkCallContextSnapshot? context)
    {
        _handlerContext = context ?? throw new InvalidOperationException("missing service context");
        WasSampled = Activity.Current is { Kind: ActivityKind.Server, IsAllDataRequested: true };
        Token = cancellationToken;
        HandlerSignal.TrySetResult();
    }

    public ValueTask DisposeAsync()
    {
        if (_handlerContext is null)
            return ValueTask.CompletedTask;
        if (!ReferenceEquals(_handlerContext, SharpLinkCallContext.Current) ||
            Interlocked.Increment(ref DisposalBegins) != 1)
            throw new InvalidOperationException("disposal context or exact ownership changed");
        var pending = Disposal.Pending;
        DisposeSignal.TrySetResult();
        return pending;
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class CountedDisposal : IValueTaskSource
    {
        private ManualResetValueTaskSourceCore<bool> _core = new() { RunContinuationsAsynchronously = true };
        private int _released;
        internal ValueTask Pending => new(this, _core.Version);
        internal void Complete()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0) return;
            if (Fault) _core.SetException(ExpectedFailure);
            else _core.SetResult(true);
        }
        public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);
        public void OnCompleted(Action<object?> callback, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
            => _core.OnCompleted(callback, state, token, flags);
        public void GetResult(short token)
        {
            if (Interlocked.Increment(ref DisposalGets) != 1)
                throw new InvalidOperationException("provider consumed its original async disposal more than once");
            _core.GetResult(token);
        }
    }
}