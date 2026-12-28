using System.Collections.Concurrent;

namespace SharpLink.IntegrationTests;

public class RuntimeInterceptorOverlapStressIntegrationTests
{
    [Test]
    public async Task ClientReplacementStressShouldOverlapInFlightRpcsAndPreserveGeneration()
    {
        await using var harness = await InterceptorHarness.CreateAsync();
        var traces = new ConcurrentDictionary<SharpLinkInvocationObservation, ConcurrentQueue<string>>();
        var gate = new ClientOverlapGate();
        var a = new CorrelatedClientInterceptor("A", traces);
        var b = new CorrelatedClientInterceptor("B", traces);
        var c = new CorrelatedClientInterceptor("C", traces);
        var d = new CorrelatedClientInterceptor("D", traces);
        harness.Client.TryReplaceInterceptors([gate, a, b]).RequirePublished();

        var firstUpdatePublished = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var updater = Task.Run(async () =>
        {
            await gate.FirstEntered.WaitAsync(TimeSpan.FromSeconds(3));
            var index = 0;
            do
            {
                harness.Client.TryReplaceInterceptors((index++ & 1) == 0
                    ? [gate, a, b]
                    : [gate, c, d]).RequirePublished();
                firstUpdatePublished.TrySetResult();
                await Task.Yield();
            }
            while (gate.EnteredCount < 32);
        });

        var nextRequest = 0;
        var workers = Enumerable.Range(0, 8).Select(async _ =>
        {
            for (var index = 0; index < 50; index++)
            {
                var request = Interlocked.Increment(ref nextRequest);
                Ensure(await harness.Service.DescribeNumberAsync(request) == request + 1,
                    "client overlap stress response");
            }
        }).ToArray();

        await gate.FirstEntered.WaitAsync(TimeSpan.FromSeconds(3));
        await firstUpdatePublished.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Ensure(!updater.IsCompleted,
            "client updater must remain active while worker RPCs are blocked in the overlap gate");
        gate.Release();

        await Task.WhenAll(workers.Append(updater)).WaitAsync(TimeSpan.FromSeconds(15));
        Ensure(gate.EnteredCount >= 32,
            "client updater must remain active until multiple worker RPCs have entered");
        Ensure(traces.Count == nextRequest,
            $"every client RPC must have one correlated trace; expected {nextRequest}, actual {traces.Count}");
        foreach (var trace in traces)
            EnsureLegalGeneration(trace.Value, GetCallId(trace.Key));
    }

    [Test]
    public async Task ServerReplacementStressShouldOverlapInFlightRpcsAndPreserveGeneration()
    {
        await using var harness = await InterceptorHarness.CreateAsync();
        var traces = new ConcurrentDictionary<SharpLinkInvocationObservation, ConcurrentQueue<string>>();
        var gate = new ServerOverlapGate();
        var a = new CorrelatedServerInterceptor("A", traces);
        var b = new CorrelatedServerInterceptor("B", traces);
        var c = new CorrelatedServerInterceptor("C", traces);
        var d = new CorrelatedServerInterceptor("D", traces);
        harness.Server.TryReplaceInterceptors([gate, a, b]).RequirePublished();

        var firstUpdatePublished = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var updater = Task.Run(async () =>
        {
            await gate.FirstEntered.WaitAsync(TimeSpan.FromSeconds(3));
            var index = 0;
            do
            {
                harness.Server.TryReplaceInterceptors((index++ & 1) == 0
                    ? [gate, a, b]
                    : [gate, c, d]).RequirePublished();
                firstUpdatePublished.TrySetResult();
                await Task.Yield();
            }
            while (gate.EnteredCount < 32);
        });

        var nextRequest = 0;
        var workers = Enumerable.Range(0, 8).Select(async _ =>
        {
            for (var index = 0; index < 50; index++)
            {
                var request = Interlocked.Increment(ref nextRequest);
                Ensure(await harness.Service.DescribeNumberAsync(request) == request + 1,
                    "server overlap stress response");
            }
        }).ToArray();

        await gate.FirstEntered.WaitAsync(TimeSpan.FromSeconds(3));
        await firstUpdatePublished.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Ensure(!updater.IsCompleted,
            "server updater must remain active while worker RPCs are blocked in the overlap gate");
        gate.Release();

        await Task.WhenAll(workers.Append(updater)).WaitAsync(TimeSpan.FromSeconds(15));
        Ensure(gate.EnteredCount >= 32,
            "server updater must remain active until multiple worker RPCs have entered");
        Ensure(traces.Count == nextRequest,
            $"every server RPC must have one correlated trace; expected {nextRequest}, actual {traces.Count}");
        foreach (var trace in traces)
            EnsureLegalGeneration(trace.Value, GetCallId(trace.Key));
    }

    private static string GetCallId(object context)
        => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(context).ToString();

    private static void EnsureLegalGeneration(ConcurrentQueue<string> trace, string callId)
    {
        var actual = trace.ToArray();
        var legal = actual.SequenceEqual(["A", "B"]) || actual.SequenceEqual(["C", "D"]);
        Ensure(legal,
            $"call {callId} must match one complete published generation; actual [{string.Join(", ", actual)}]");
    }

    private static void Ensure(bool condition, string name)
    {
        if (!condition)
            throw new Exception($"assert failed: {name}");
    }

    private sealed class ClientOverlapGate : ISharpLinkInterceptor
    {
        private readonly TaskCompletionSource _firstEntered =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _enteredCount;

        public Task FirstEntered => _firstEntered.Task;
        public int EnteredCount => Volatile.Read(ref _enteredCount);

        public void Release() => _release.TrySetResult();

        public async ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
            TRequest request, SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next)
        {
            if (Interlocked.Increment(ref _enteredCount) == 1)
                _firstEntered.TrySetResult();
            await _release.Task.ConfigureAwait(false);
            return await next.InvokeAsync(request).ConfigureAwait(false);
        }
    }

    private sealed class ServerOverlapGate : ISharpLinkInterceptor
    {
        private readonly TaskCompletionSource _firstEntered =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _enteredCount;

        public Task FirstEntered => _firstEntered.Task;
        public int EnteredCount => Volatile.Read(ref _enteredCount);

        public void Release() => _release.TrySetResult();

        public async ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
            TRequest request, SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next)
        {
            if (Interlocked.Increment(ref _enteredCount) == 1)
                _firstEntered.TrySetResult();
            await _release.Task.ConfigureAwait(false);
            return await next.InvokeAsync(request).ConfigureAwait(false);
        }
    }

    private sealed class CorrelatedClientInterceptor(
        string id,
        ConcurrentDictionary<SharpLinkInvocationObservation, ConcurrentQueue<string>> traces)
        : ISharpLinkInterceptor
    {
        public ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
            TRequest request, SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next)
        {
            traces.GetOrAdd(next.Observe(), static _ => new ConcurrentQueue<string>()).Enqueue(id);
            return next.InvokeAsync(request);
        }
    }

    private sealed class CorrelatedServerInterceptor(
        string id,
        ConcurrentDictionary<SharpLinkInvocationObservation, ConcurrentQueue<string>> traces)
        : ISharpLinkInterceptor
    {
        public ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
            TRequest request, SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next)
        {
            traces.GetOrAdd(next.Observe(), static _ => new ConcurrentQueue<string>()).Enqueue(id);
            return next.InvokeAsync(request);
        }
    }
}
