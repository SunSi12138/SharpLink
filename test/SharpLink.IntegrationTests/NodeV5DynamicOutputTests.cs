using System.Text.Json.Nodes;
using SharpLink.DynamicClient;
using SharpLink.DynamicClient.Emit;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

[RpcContract, SharpLinkDiscoverable]
public interface INodeV5OutputLifecycle : IService
{
    IAsyncEnumerable<int> RangeAsync(int count, CancellationToken token);
    IAsyncEnumerable<int> JoinAsync(IAsyncEnumerable<int> left, IAsyncEnumerable<int> right, CancellationToken token);
}

public sealed partial class NodeV5Tests
{
    private sealed class OutputLifecycle : INodeV5OutputLifecycle
    {
        internal int Ranges;
        internal int Joins;
        internal TaskCompletionSource<bool>? Stopped;

        public async IAsyncEnumerable<int> RangeAsync(int count, [EnumeratorCancellation] CancellationToken token)
        {
            Interlocked.Increment(ref Ranges);
            for (int i = 0; i < count; i++)
            {
                await Task.Yield();
                token.ThrowIfCancellationRequested();
                yield return i;
            }
        }

        public async IAsyncEnumerable<int> JoinAsync(IAsyncEnumerable<int> left, IAsyncEnumerable<int> right,
            [EnumeratorCancellation] CancellationToken token)
        {
            Interlocked.Increment(ref Joins);
            var stopped = Stopped;
            try
            {
                await using var first = left.GetAsyncEnumerator(token);
                await using var second = right.GetAsyncEnumerator(token);
                if (!await first.MoveNextAsync()) yield break;
                yield return first.Current;
                // Grant both inputs only after the reader requests the second output.
                await Task.WhenAll(first.MoveNextAsync().AsTask(), second.MoveNextAsync().AsTask());
            }
            finally { stopped?.TrySetResult(token.IsCancellationRequested); }
        }
    }

    private static Dictionary<string, IAsyncEnumerable<T>> OutputInputs<T>(
        IAsyncEnumerable<T> left, IAsyncEnumerable<T> right)
        => new() { ["right"] = right, ["left"] = left };

    [Test]
    public async Task OutputDeadlineStartsAtCreationAndOnlyFirstReadAdmitsAPlanCall()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = guard.Token;
        var pipe = "n5-output-" + Guid.NewGuid().ToString("N");
        var clock = new ManualTimeProvider();
        var limit = TimeSpan.FromSeconds(5);
        var service = new OutputLifecycle();
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("in", pipe)
            .AllowAnonymous("in").AllowDiscovery("in").Build();
        await using var registration = await server.CreateServiceAsync<INodeV5OutputLifecycle>(service, Expose.On("in"), ct);
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("out", pipe).AllowAnonymous("out")
            .ConfigureRuntime(b => b.UseTimeProvider(clock)).UseLimits(new() { CallTimeout = limit }).Build();
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        await using var peer = await client.OpenSessionAsync("out", ct);
        var proxy = peer.GetProxy<INodeV5OutputLifecycle>();
        var view = await SharpLinkDynamicClient.CreateAsync(peer, nameof(INodeV5OutputLifecycle), ct);
        await view.PrepareAsync(limit, ct);
        int pulls = 0;

        await Exercise(() => proxy.RangeAsync(2, ct), () => proxy.JoinAsync(Empty<int>(), Empty<int>(), ct),
            static n => n);
        using var utf8 = view.CreatePlan();
        await Exercise(() => utf8.BindMethod("RangeAsync").InvokeUtf8ServerStreamingAsync("[2]"u8.ToArray(), ct),
            () => utf8.BindMethod("JoinAsync").InvokeUtf8DuplexAsync(default,
                OutputInputs(Empty<ReadOnlyMemory<byte>>(), Empty<ReadOnlyMemory<byte>>()), ct),
            static bytes => JsonNode.Parse(bytes)!.GetValue<int>(), utf8);
        using var nodes = view.CreatePlan();
        await Exercise(() => nodes.BindMethod("RangeAsync").InvokeNodeServerStreamingAsync(new JsonArray(2), ct),
            () => nodes.BindMethod("JoinAsync").InvokeNodeDuplexAsync(null,
                OutputInputs(Empty<JsonNode?>(), Empty<JsonNode?>()), ct), static n => n!.GetValue<int>(), nodes);
        using var emit = view.CreatePlan(DynamicExecutionPolicy.EmitRequired, new SharpLinkEmitProvider());
        var range = emit.BindMethod("RangeAsync");
        await Exercise(() => range.InvokeServerStreamingAsync(range.CreateArguments(2), ct),
            () => emit.BindMethod("JoinAsync").InvokeDuplexAsync(null,
                OutputInputs(Empty<object?>(), Empty<object?>()), ct), static n => (int)n!, emit);
        Check(service.Ranges == 4 && service.Joins == 0 && pulls == 0, "An inadmissible stream reached user code.");

        async IAsyncEnumerable<T> Empty<T>()
        {
            Interlocked.Increment(ref pulls);
            await Task.Yield();
            yield break;
        }

        async Task Exercise<T>(Func<IAsyncEnumerable<T>> open, Func<IAsyncEnumerable<T>> duplex, Func<T, int> decode,
            DynamicExecutionPlan? plan = null)
        {
            var before = service.Ranges;
            var expired = open();
            var expiredDuplex = duplex();
            clock.Advance(limit);
            await using var late = expired.GetAsyncEnumerator(ct);
            await using var lateDuplex = expiredDuplex.GetAsyncEnumerator(ct);
            await ExpectAsync<SharpLinkException>(() => late.MoveNextAsync().AsTask(),
                e => e.Code == SharpLinkErrorCode.DeadlineExceeded);
            await ExpectAsync<SharpLinkException>(() => lateDuplex.MoveNextAsync().AsTask(),
                e => e.Code == SharpLinkErrorCode.DeadlineExceeded);

            await using var active = open().GetAsyncEnumerator(ct);
            await using var dormant = open().GetAsyncEnumerator(ct);
            await using var waiting = duplex().GetAsyncEnumerator(ct);
            Check(service.Ranges == before && service.Joins == 0, "Claiming a reader dispatched a request.");
            Check(await active.MoveNextAsync() && decode(active.Current) == 0, "Missing first output.");
            if (plan != null)
            {
                plan.Dispose();
                await ExpectAsync<ObjectDisposedException>(() => dormant.MoveNextAsync().AsTask(), _ => true);
                await ExpectAsync<ObjectDisposedException>(() => waiting.MoveNextAsync().AsTask(), _ => true);
            }
            Check(await active.MoveNextAsync() && decode(active.Current) == 1 && !await active.MoveNextAsync(),
                "An admitted stream lost its plan.");
            Check(service.Ranges == before + 1 && service.Joins == 0, "Expected exactly one server invocation.");
        }
    }

    [Test]
    [NotInParallel]
    public async Task DuplexProducerFailurePreservesPrefixAndCancelsSiblingWithoutReplay()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = guard.Token;
        var pipe = "n5-prefix-" + Guid.NewGuid().ToString("N");
        var service = new OutputLifecycle();
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("in", pipe)
            .AllowAnonymous("in").AllowDiscovery("in").Build();
        await using var registration = await server.CreateServiceAsync<INodeV5OutputLifecycle>(service, Expose.On("in"), ct);
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("out", pipe).AllowAnonymous("out").Build();
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        await using var peer = await client.OpenSessionAsync("out", ct);
        var proxy = peer.GetProxy<INodeV5OutputLifecycle>();
        var view = await SharpLinkDynamicClient.CreateAsync(peer, nameof(INodeV5OutputLifecycle), ct);
        using var plan = view.CreatePlan(DynamicExecutionPolicy.PreferEmit, new SharpLinkEmitProvider());
        var emitted = plan.BindMethod("JoinAsync");
        var interpreted = view.BindMethod("JoinAsync");
        Check(emitted.Backend == DynamicBackend.Emit, "Expected a compiled method.");

        using var samples = new FailureSamples();
        await Replay<int, int>(7, (a, b) => proxy.JoinAsync(a, b, ct), static n => n);
        await Replay<ReadOnlyMemory<byte>, byte[]>("7"u8.ToArray(),
            (a, b) => interpreted.InvokeUtf8DuplexAsync(default, OutputInputs(a, b), ct),
            static bytes => JsonNode.Parse(bytes)!.GetValue<int>());
        await Replay<object?, object?>(7, (a, b) => emitted.InvokeDuplexAsync(null, OutputInputs(a, b), ct),
            static n => (int)n!);
        Check(service.Joins == 3, "A failed duplex request was replayed.");
        Check(samples.Calls.Length == 3 && samples.Attempts.Length == 3, "Missing dynamic duplex terminal.");
        foreach (var span in samples.Calls.Concat(samples.Attempts))
            CheckFailureEvent(span, SharpLinkErrorCode.Internal, "Upload", "application", true);

        async Task Replay<T, TResult>(T prefix,
            Func<IAsyncEnumerable<T>, IAsyncEnumerable<T>, IAsyncEnumerable<TResult>> invoke, Func<TResult, int> decode)
        {
            var before = service.Joins;
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var stopped = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var remote = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            service.Stopped = remote;
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var fault = new InvalidOperationException("input failed after the prefix");
            var output = invoke(Fail(), Block());
            await using var reader = output.GetAsyncEnumerator(ct);
            Check(await reader.MoveNextAsync() && decode(reader.Current) == 7, "Lost the delivered prefix.");
            Check(!started.Task.IsCompleted, "The right input was pulled before receiving credit.");
            try
            {
                await ExpectAsync<InvalidOperationException>(() => reader.MoveNextAsync().AsTask(), e => ReferenceEquals(e, fault));
                CheckFailureEvent(samples.Calls.Last(), SharpLinkErrorCode.Internal, "Upload", "application", true);
            }
            finally { release.TrySetResult(); }
            Check(await stopped.Task.WaitAsync(ct) && await remote.Task.WaitAsync(ct) && !ct.IsCancellationRequested,
                "Producer failure did not cancel the sibling and remote service.");
            Check(service.Joins == before + 1, "Unexpected retry after the first output.");

            async IAsyncEnumerable<T> Fail([EnumeratorCancellation] CancellationToken token = default)
            {
                yield return prefix;
                await started.Task.WaitAsync(token);
                throw fault;
            }

            async IAsyncEnumerable<T> Block([EnumeratorCancellation] CancellationToken token = default)
            {
                started.TrySetResult();
                try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
                finally
                {
                    // The call and its diagnostics must finish before the
                    // generated writer joins this sibling.
                    await release.Task.WaitAsync(ct);
                    stopped.TrySetResult(token.IsCancellationRequested);
                }
                yield break;
            }
        }
    }
}
