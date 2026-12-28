using System.Threading.Tasks.Sources;

namespace SharpLink.UnitTests;

public sealed class ServerResponseOnlyTests
{
    [Test]
    public void InlineTerminalAndResponseFailuresShouldEscapeSynchronouslyAndRestoreAmbientState()
    {
        var ambient = new AsyncLocal<int> { Value = 1 };
        var failure = new SharpLinkException(SharpLinkErrorCode.Unavailable, "inline");
        var response = new Response(() =>
        {
            ambient.Value = 3;
            throw failure;
        });
        var chain = new RpcGeneratedUnaryInterceptors([UnaryInterceptorStage.Response(response)]);
        ExpectInlineFailure(() =>
        {
            ambient.Value = 2;
            throw failure;
        });
        ExpectInlineFailure(() => ValueTask.FromException<int>(failure));
        Check(response.Hits == 0, "a terminal failure must bypass response transforms");
        ExpectInlineFailure(() => ValueTask.FromResult(41));
        Check(response.Hits == 1, "the failing response transform must run exactly once");

        void ExpectInlineFailure(Func<ValueTask<int>> invoke)
        {
            try
            {
                _ = Run(chain, new Terminal(invoke));
                throw new InvalidOperationException("the error must reach the synchronous dispatch catch");
            }
            catch (SharpLinkException error)
            {
                Check(ReferenceEquals(error, failure) && ambient.Value == 1,
                    "the dispatch owner must receive the original exception in its own context");
            }
        }
    }

    [Test]
    public async Task TerminalCompletingAfterFirstStatusReadShouldBeConsumedOnce()
    {
        var source = new CompletingSource();
        var response = new Response();
        var chain = new RpcGeneratedUnaryInterceptors([UnaryInterceptorStage.Response(response)]);
        var result = await Run(chain, new Terminal(() => new ValueTask<int>(source, 0)));
        Check(result == 42 && source.Reads == 1 && response.Hits == 1,
            "completion during launch must consume and transform the terminal once");
    }

    [Test]
    public async Task DetachedResponseOnlyShouldDrainLateSuccessAndPropagateFaults()
    {
        var ambient = new AsyncLocal<int> { Value = 11 };
        var observedAmbient = 0;
        var response = new Response(() => observedAmbient = ambient.Value);
        var chain = new RpcGeneratedUnaryInterceptors([UnaryInterceptorStage.Response(response)], detachedResults: true);
        var method = new RpcMethodDescriptor(1, 1, RpcMethodKind.Unary, HasResponsePayload: true,
            HasClientStreams: false, HasMethodTimeout: false, MethodTimeout: null);

        var tcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = chain.InvokeAsync<int, int, Terminal>(0, new(method, default, default), new(() => new(tcs.Task)));
        ambient.Value = 99;
        tcs.SetResult(7);
        Check(await pending.ConfigureAwait(false) == 7 && response.Hits == 1 && observedAmbient == 11,
            "client response-only observer must transform async results in the entry ExecutionContext");

        var expected = new SharpLinkException(SharpLinkErrorCode.Unavailable, "client-fault");
        var faulted = chain.InvokeAsync<int, int, Terminal>(0, new(method, default, default),
            new(() => ValueTask.FromException<int>(expected)));
        try
        {
            await faulted.ConfigureAwait(false);
            throw new InvalidOperationException("expected faulted client response-only call");
        }
        catch (SharpLinkException actual) when (ReferenceEquals(actual, expected))
        {
        }
        Check(response.Hits == 1, "faulted client response-only call must bypass transform");

        using var cts = new CancellationTokenSource();
        var late = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var canceledWait = chain.InvokeAsync<int, int, Terminal>(0, new(method, default, cts.Token), new(() => new(late.Task)));
        cts.Cancel();
        late.SetResult(13);
        Check(await canceledWait.ConfigureAwait(false) == 13 && response.Hits == 1,
            "late physical success after cancellation must bypass client response-only transform");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ResponseHooksShouldRetainTheirOwnEntryContext(bool detachedResults)
    {
        var ambient = new AsyncLocal<int> { Value = 1 };
        for (var count = 1; count <= 2; count++)
        {
            var outer = new Response(CheckEntry);
            var inner = new Response(CheckEntry);
            var chain = count == 1
                ? new RpcGeneratedUnaryInterceptors([UnaryInterceptorStage.Response(outer)], detachedResults)
                : new RpcGeneratedUnaryInterceptors([UnaryInterceptorStage.Response(outer), UnaryInterceptorStage.Response(inner)], detachedResults);
            var inlineSource = new ContextSource(ambient);
            inlineSource.Complete();
            var inline = Run(chain, new Terminal(() => Invoke(new ValueTask<int>(inlineSource, 0))));
            Check(await inline == 42 && ambient.Value == 1, "inline response context was not restored");
            var source = new ContextSource(ambient);
            var pending = Run(chain, new Terminal(() => Invoke(new ValueTask<int>(source, 0))));
            Check(!pending.IsCompleted && ambient.Value == 1, "pending terminal leaked its context");
            source.Complete();
            Check(await pending == 42 && ambient.Value == 1 && outer.Hits == 2 && inner.Hits == 2 * (count - 1),
                "pending response hooks must each run once in isolation");
        }

        ValueTask<int> Invoke(ValueTask<int> result)
        {
            ambient.Value = 2;
            return result;
        }

        void CheckEntry()
        {
            Check(ambient.Value == 1, "response hook inherited a nested AsyncLocal change");
            ambient.Value = 3;
        }
    }

    [Test]
    public async Task DetachedInlineCancellationStaysFaultedAndPreservesExceptionIdentity()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var failure = new OperationCanceledException("application cancellation", cancellation.Token);
        var response = new Response(() => throw failure);
        var chain = new RpcGeneratedUnaryInterceptors([UnaryInterceptorStage.Response(response)], detachedResults: true);
        await VerifyFaultAsync(new Terminal(() => throw failure));
        await VerifyFaultAsync(new Terminal(() => ValueTask.FromException<int>(failure)));
        await VerifyFaultAsync(new Terminal(() => ValueTask.FromResult(1)));
        Check(response.Hits == 1, "only successful terminal results can enter the hook");

        // An already suspended source retains the normal cancellation status,
        // including when it rents the previous synchronous fault's observer.
        var pending = new TaskCompletionSource<int>();
        var asynchronous = Run(chain, new Terminal(() => new(pending.Task)));
        Check(!asynchronous.IsCompleted, "the terminal must be pending before cancellation");
        pending.SetException(failure);
        Check(SpinWait.SpinUntil(() => asynchronous.IsCompleted, TimeSpan.FromSeconds(2)) &&
            asynchronous.IsCanceled && !asynchronous.IsFaulted, "the synchronous fault flag leaked across reuse");
        try { _ = await asynchronous; }
        catch (OperationCanceledException actual) when (ReferenceEquals(actual, failure)) { return; }
        throw new InvalidOperationException("pending cancellation lost its identity");

        async Task VerifyFaultAsync(Terminal terminal)
        {
            var result = Run(chain, terminal);
            Check(result.IsCompleted && result.IsFaulted && !result.IsCanceled,
                "detached inline errors must match ValueTask.FromException");
            var task = result.AsTask();
            Check(task.IsFaulted, "the client deadline adapter must receive a faulted Task");
            try { _ = await task; }
            catch (OperationCanceledException actual) when (ReferenceEquals(actual, failure)) { return; }
            throw new InvalidOperationException("inline cancellation lost its identity");
        }
    }

    [Test]
    public async Task DetachedReceiptRejectsPrematureAndStaleConsumption()
    {
        var response = new Response();
        var chain = new RpcGeneratedUnaryInterceptors([UnaryInterceptorStage.Response(response)], detachedResults: true);
        var first = new TaskCompletionSource<int>();
        var pending = Run(chain, new Terminal(() => new(first.Task)));
        var stale = pending.GetAwaiter();
        RejectRead();
        first.SetResult(11);
        Check(await pending == 11, "a premature read must leave the first observation intact");

        var second = new TaskCompletionSource<int>();
        var current = Run(chain, new Terminal(() => new(second.Task)));
        RejectRead();
        second.SetResult(12);
        RejectRead();
        Check(await current == 12 && response.Hits == 2, "a stale read must not reset the next lease");

        void RejectRead()
        {
            try { _ = stale.GetResult(); }
            catch (InvalidOperationException) { return; }
            throw new Exception("an invalid observer read succeeded");
        }
    }

    [Test]
    [NotInParallel]
    public Task AbandonedClientReceiptStillObservesItsTerminalFault()
        => TaskFaultAssert.ObservedAsync(new InvalidOperationException("abandoned terminal"), static failure =>
        {
            var response = new Response();
            var chain = new RpcGeneratedUnaryInterceptors([UnaryInterceptorStage.Response(response)], detachedResults: true);
            _ = Run(chain, new Terminal(() => ValueTask.FromException<int>(failure)));
            var pending = new TaskCompletionSource<int>();
            _ = Run(chain, new Terminal(() => new(pending.Task)));
            pending.SetException(failure);
            Check(response.Hits == 0, "a failed terminal cannot invoke a response hook");
            return Task.CompletedTask;
        });

    [Test]
    public async Task DetachedClientObserverReportsClockAndHookFailuresOnce()
    {
        var error = new InvalidOperationException("client observer failure");
        var clock = new FailingClock(error);
        var method = new RpcMethodDescriptor(1, 1, RpcMethodKind.Unary, true, false, false, null);
        var call = new SharpLinkCallContextValue(null, null, null, RpcDeadline.Create(TimeSpan.FromMinutes(1), clock), clock);
        var response = new Response(() => throw error);
        var chain = new RpcGeneratedUnaryInterceptors([UnaryInterceptorStage.Response(response)], detachedResults: true);
        foreach (var failClock in new[] { true, false })
        {
            clock.Fail = false;
            var pending = new TaskCompletionSource<int>();
            var result = chain.InvokeAsync<int, int, Terminal>(0, new(method, call, default), new(() => new(pending.Task)));
            clock.Fail = failClock;
            pending.SetResult(1);
            Exception? observed = null;
            try { _ = await result.AsTask().WaitAsync(TimeSpan.FromSeconds(2)); }
            catch (Exception exception) { observed = exception; }
            Check(ReferenceEquals(observed, error), "the caller must receive the original callback failure");
        }
        Check(response.Hits == 1, "a clock failure must prevent the transform");
    }

    private sealed class FailingClock(Exception error) : TimeProvider
    {
        internal bool Fail;
        public override long GetTimestamp() => Fail ? throw error : 0;
    }

    private sealed class ContextSource(AsyncLocal<int> ambient) : IValueTaskSource<int>
    {
        private ManualResetValueTaskSourceCore<int> _core;
        internal void Complete() => _core.SetResult(42);
        public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);

        public int GetResult(short token)
        {
            Check(ambient.Value == 2, "the terminal must retain its own context until consumption");
            ambient.Value = 4;
            return _core.GetResult(token);
        }

        public void OnCompleted(Action<object?> continuation, object? state, short token,
            ValueTaskSourceOnCompletedFlags flags) => _core.OnCompleted(continuation, state, token, flags);
    }

    private static ValueTask<int> Run(RpcGeneratedUnaryInterceptors chain, Terminal terminal)
    {
        var method = new RpcMethodDescriptor(1, 1, RpcMethodKind.Unary, HasResponsePayload: true,
            HasClientStreams: false, HasMethodTimeout: false, MethodTimeout: null);
        return chain.InvokeAsync<int, int, Terminal>(0, new(method, default, default), terminal);
    }

    private readonly struct Terminal(Func<ValueTask<int>> invoke) : IRpcGeneratedUnaryTerminal<int, int>
    {
        public ValueTask<int> InvokeAsync(int request, SharpLink.Sdk.SharpLinkMetadata? metadata) => invoke();
    }

    private sealed class Response(Action? observe = null) : ISharpLinkInterceptor
    {
        internal int Hits { get; private set; }

        public TResponse OnResponse<TResponse>(TResponse response, SharpLinkUnaryCallContext context)
        {
            Hits++;
            observe?.Invoke();
            return response;
        }
    }

    // The first poll observes a pending operation that completes before the
    // caller can poll again or register a continuation.
    private sealed class CompletingSource : IValueTaskSource<int>
    {
        private ManualResetValueTaskSourceCore<int> _core;
        internal int Reads { get; private set; }

        public ValueTaskSourceStatus GetStatus(short token)
        {
            var status = _core.GetStatus(token);
            if (status == ValueTaskSourceStatus.Pending)
                _core.SetResult(42);
            return status;
        }

        public int GetResult(short token)
        {
            Reads++;
            return _core.GetResult(token);
        }

        public void OnCompleted(Action<object?> continuation, object? state, short token,
            ValueTaskSourceOnCompletedFlags flags) => _core.OnCompleted(continuation, state, token, flags);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
