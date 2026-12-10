namespace SharpLink.UnitTests;

public sealed class UnaryStageReceiptForwardingTests
{
    [Test]
    public async Task PendingAroundChainSharesAReceiptWhenItReturnsNextUnchanged()
    {
        var reply = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var inner = new Forwarder();
        var result = Run([new(new Forwarder()), new(new Forwarder()), new(inner)], reply.Task);
        var pending = !result.IsCompleted;
        var shared = result.Equals(inner.Child);
        reply.SetResult(42);

        Check(pending && shared, "The three around stages must forward the same pending receipt.");
        Check(await result.AsTask().WaitAsync(TimeSpan.FromSeconds(5)) == 42, "The receipt must deliver the terminal result.");
    }

    [Test]
    public async Task DirectForwardingDoesNotCrossAnExecutionContextBoundary()
    {
        var ambient = new AsyncLocal<string?>();
        var reply = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        string? terminalContext = null;
        var inner = new Forwarder(() => ambient.Value = "inner");
        ambient.Value = "outer";
        var result = Run([new(new Forwarder()), new(inner)], reply.Task, () => terminalContext = ambient.Value);
        var shared = result.Equals(inner.Child);
        var afterLaunch = ambient.Value;
        reply.SetResult(23);

        Check(await result.AsTask().WaitAsync(TimeSpan.FromSeconds(5)) == 23, "The split receipts must deliver the terminal result.");
        Check(!shared && terminalContext == "inner" && afterLaunch == "outer" && ambient.Value == "outer",
            "The outer stage must preserve its ambient context without adopting the inner receipt.");
    }

    [Test]
    public async Task AnUnwrappedPendingTerminalNeverSharesAReceipt()
    {
        var reply = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var inner = new Forwarder();
        // No clock means no progress probe, but a declared deadline still keeps
        // this terminal out of the framework's pooled await wrapper.
        var call = new SharpLinkCallContextValue(null, null, null, RpcDeadline.FromTimestamp(long.MaxValue), null);
        var result = Run([new(new Forwarder()), new(inner)], reply.Task, call: call);
        var pending = !result.IsCompleted;
        var shared = result.Equals(inner.Child);
        reply.SetResult(17);

        Check(pending && !shared, "An arbitrary pending source must retain the original observation boundaries.");
        Check(await result.AsTask().WaitAsync(TimeSpan.FromSeconds(5)) == 17, "The unchanged path must return the terminal result.");
    }

    [Test]
    public async Task ClientStreamingAroundChainNeverSharesAReceipt()
    {
        var reply = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var inner = new Forwarder();
        var result = Run([new(new Forwarder()), new(inner)], reply.Task, kind: RpcMethodKind.ClientStreaming);
        var pending = !result.IsCompleted;
        var shared = result.Equals(inner.Child);
        reply.SetResult(29);

        Check(pending && !shared, "Pending streaming stages must not use the Unary forwarding path.");
        Check(await result.AsTask().WaitAsync(TimeSpan.FromSeconds(5)) == 29, "The unchanged path must return the terminal result.");
    }

    [Test]
    public async Task LegacyUnaryCompatibilityStageNeverSharesAReceipt()
    {
        var reply = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var capture = new Forwarder();
        var result = Run([new(new LegacyForwarder(capture)), new(new Forwarder())], reply.Task);
        var pending = !result.IsCompleted;
        var shared = result.Equals(capture.Child);
        reply.SetResult(41);

        Check(pending && !shared, "Legacy Unary compatibility stages must retain their own observation boundaries.");
        Check(await result.AsTask().WaitAsync(TimeSpan.FromSeconds(5)) == 41, "The unchanged path must return the terminal result.");
    }

    private static ValueTask<int> Run(UnaryInterceptorStage[] stages, Task<int> reply, Action? observe = null,
        SharpLinkCallContextValue call = default, RpcMethodKind kind = RpcMethodKind.Unary)
    {
        var method = new RpcMethodDescriptor(1, 1, kind, HasResponsePayload: true,
            HasClientStreams: kind == RpcMethodKind.ClientStreaming, HasMethodTimeout: false, MethodTimeout: null);
        return UnaryStageLease<int, int, Terminal>.Run(stages, 0, new(method, call, default),
            new(reply, observe), detachedResults: true);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private readonly struct Terminal(Task<int> reply, Action? observe) : IRpcGeneratedUnaryTerminal<int, int>
    {
        public ValueTask<int> InvokeAsync(int request)
        {
            observe?.Invoke();
            return new(reply);
        }
    }

    private sealed class LegacyForwarder(Forwarder capture) : ISharpLinkUnaryInterceptor
    {
        public ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
            TRequest request, SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next)
            => capture.InvokeAsync(request, context, next);
    }

    private sealed class Forwarder(Action? before = null) : ISharpLinkInterceptor
    {
        internal ValueTask<int> Child { get; private set; }

        public ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
            TRequest request, SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next)
        {
            before?.Invoke();
            var child = next.InvokeAsync(request);
            Child = (ValueTask<int>)(object)child;
            return child;
        }
    }
}
