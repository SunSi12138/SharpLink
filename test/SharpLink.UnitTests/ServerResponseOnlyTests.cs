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
        var chain = new RpcGeneratedUnaryInterceptors([new(response)]);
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
        var chain = new RpcGeneratedUnaryInterceptors([new(response)]);
        var result = await Run(chain, new Terminal(() => new ValueTask<int>(source, 0)));
        Check(result == 42 && source.Reads == 1 && response.Hits == 1,
            "completion during launch must consume and transform the terminal once");
    }

    [Test]
    public async Task ResponseHooksShouldRetainTheirOwnEntryContext()
    {
        var ambient = new AsyncLocal<int> { Value = 1 };
        for (var count = 1; count <= 2; count++)
        {
            var outer = new Response(CheckEntry);
            var inner = new Response(CheckEntry);
            var chain = count == 1
                ? new RpcGeneratedUnaryInterceptors([new(outer)])
                : new RpcGeneratedUnaryInterceptors([new(outer), new(inner)]);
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
        public ValueTask<int> InvokeAsync(int request) => invoke();
    }

    private sealed class Response(Action? observe = null) : ISharpLinkResponseInterceptor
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
