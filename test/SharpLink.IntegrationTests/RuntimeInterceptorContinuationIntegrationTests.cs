using System.Collections.Concurrent;

namespace SharpLink.IntegrationTests;

public class RuntimeInterceptorContinuationIntegrationTests
{
    [Test]
    public async Task ClientReplacementBeforeDownstreamNextAdvancesShouldRetainCapturedGeneration()
    {
        await using var harness = await InterceptorHarness.CreateAsync();
        var log = new ConcurrentQueue<string>();
        var a = new AwaitingClientInterceptor("A", log);
        var b = new GatedNextClientInterceptor("B", log);
        var c = new AwaitingClientInterceptor("C", log);
        var x = new AwaitingClientInterceptor("X", log);
        var y = new AwaitingClientInterceptor("Y", log);
        var z = new AwaitingClientInterceptor("Z", log);
        harness.Client.TryReplaceInterceptors([a, b, c]).RequirePublished();

        var first = InvokeClientStreamingAsync(harness.Service, Task.CompletedTask);
        await b.Entered;
        Ensure(!first.IsCompleted,
            "client-streaming invocation must remain pending before the delayed interceptor advances to next");
        EnsureSequence(log, "A:before", "B:before");

        harness.Client.TryReplaceInterceptors([x, y, z]).RequirePublished();
        b.Release();
        await first;
        await Task.WhenAll(a.Completed, b.Completed, c.Completed);
        EnsureSequence(log, "A:before", "B:before", "C:before", "C:after", "B:after", "A:after");

        Clear(log);
        await InvokeClientStreamingAsync(harness.Service, Task.CompletedTask);
        await Task.WhenAll(x.Completed, y.Completed, z.Completed);
        EnsureSequence(log, "X:before", "Y:before", "Z:before", "Z:after", "Y:after", "X:after");
    }

    [Test]
    public async Task ServerReplacementBeforeDownstreamNextAdvancesShouldRetainCapturedGeneration()
    {
        await using var harness = await InterceptorHarness.CreateAsync();
        var log = new ConcurrentQueue<string>();
        var a = new AwaitingServerInterceptor("A", log);
        var b = new GatedNextServerInterceptor("B", log);
        var c = new AwaitingServerInterceptor("C", log);
        var x = new AwaitingServerInterceptor("X", log);
        var y = new AwaitingServerInterceptor("Y", log);
        var z = new AwaitingServerInterceptor("Z", log);
        harness.Server.TryReplaceInterceptors([a, b, c]).RequirePublished();

        var first = InvokeUnaryAsync(harness.Service);
        await b.Entered;
        Ensure(!first.IsCompleted,
            "server unary invocation must remain pending before the delayed interceptor advances to next");
        EnsureSequence(log, "A:before", "B:before");

        harness.Server.TryReplaceInterceptors([x, y, z]).RequirePublished();
        b.Release();
        await first;
        await Task.WhenAll(a.Completed, b.Completed, c.Completed);
        EnsureSequence(log, "A:before", "B:before", "C:before", "C:after", "B:after", "A:after");

        Clear(log);
        await InvokeUnaryAsync(harness.Service);
        await Task.WhenAll(x.Completed, y.Completed, z.Completed);
        EnsureSequence(log, "X:before", "Y:before", "Z:before", "Z:after", "Y:after", "X:after");
    }

    [Test]
    public async Task BuildConfiguredInterceptorsShouldBeDisableableWithEmptyRuntimeSnapshot()
    {
        var clientLog = new ConcurrentQueue<string>();
        var serverLog = new ConcurrentQueue<string>();
        var initialClient = new AwaitingClientInterceptor("client-build", clientLog);
        var initialServer = new AwaitingServerInterceptor("server-build", serverLog);
        await using var harness = await InterceptorHarness.CreateAsync(initialClient, initialServer);

        Ensure(await harness.Service.DescribeNumberAsync(1) == 2, "build-configured interceptor result");
        await Task.WhenAll(initialClient.Completed, initialServer.Completed).WaitAsync(TimeSpan.FromSeconds(3));
        EnsureSequence(clientLog, "client-build:before", "client-build:after");
        EnsureSequence(serverLog, "server-build:before", "server-build:after");

        Clear(clientLog);
        Clear(serverLog);
        harness.Client.TryReplaceInterceptors([]).RequirePublished();
        harness.Server.TryReplaceInterceptors([]).RequirePublished();

        Ensure(await harness.Service.DescribeNumberAsync(2) == 3, "disabled build generation result");
        Ensure(clientLog.IsEmpty, "empty runtime client snapshot must disable the Build interceptor generation");
        Ensure(serverLog.IsEmpty, "empty runtime server snapshot must disable the Build interceptor generation");
    }

    private static async Task InvokeUnaryAsync(IInterceptorTestService service)
    {
        var result = await service.DescribeNumberAsync(9);
        Ensure(result == 10, $"unary result expected 10, actual {result}");
    }

    private static async Task InvokeClientStreamingAsync(IInterceptorTestService service, Task requestRelease)
    {
        Ensure(await service.SumStreamAsync(
            SingleValue(requestRelease),
            CancellationToken.None) == 10,
            "client-streaming result");
    }

    private static async IAsyncEnumerable<int> SingleValue(Task release)
    {
        await release.ConfigureAwait(false);
        yield return 10;
    }

    private static void EnsureSequence(ConcurrentQueue<string> log, params string[] expected)
    {
        var actual = log.ToArray();
        Ensure(actual.SequenceEqual(expected),
            $"pipeline order expected [{string.Join(", ", expected)}], actual [{string.Join(", ", actual)}]");
    }

    private static void Clear(ConcurrentQueue<string> log)
    {
        while (log.TryDequeue(out _))
        {
        }
    }

    private static void Ensure(bool condition, string name)
    {
        if (!condition)
            throw new Exception($"assert failed: {name}");
    }

    private sealed class AwaitingClientInterceptor(string id, ConcurrentQueue<string> log)
        : ISharpLinkInterceptor
    {
        private readonly TaskCompletionSource _completed =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Completed => _completed.Task;

        public async ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
            TRequest request, SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next)
        {
            log.Enqueue($"{id}:before");
            try
            {
                return await next.InvokeAsync(request).ConfigureAwait(false);
            }
            finally
            {
                log.Enqueue($"{id}:after");
                _completed.TrySetResult();
            }
        }
    }

    private sealed class GatedNextClientInterceptor(string id, ConcurrentQueue<string> log)
        : ISharpLinkInterceptor
    {
        private readonly TaskCompletionSource _entered =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _completed =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Entered => _entered.Task;
        public Task Completed => _completed.Task;
        public void Release() => _release.TrySetResult();

        public async ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
            TRequest request, SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next)
        {
            log.Enqueue($"{id}:before");
            _entered.TrySetResult();
            await _release.Task.ConfigureAwait(false);
            try
            {
                return await next.InvokeAsync(request).ConfigureAwait(false);
            }
            finally
            {
                log.Enqueue($"{id}:after");
                _completed.TrySetResult();
            }
        }
    }

    private sealed class AwaitingServerInterceptor(string id, ConcurrentQueue<string> log)
        : ISharpLinkInterceptor
    {
        private readonly TaskCompletionSource _completed =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Completed => _completed.Task;

        public async ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
            TRequest request, SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next)
        {
            log.Enqueue($"{id}:before");
            try
            {
                return await next.InvokeAsync(request).ConfigureAwait(false);
            }
            finally
            {
                log.Enqueue($"{id}:after");
                _completed.TrySetResult();
            }
        }
    }

    private sealed class GatedNextServerInterceptor(string id, ConcurrentQueue<string> log)
        : ISharpLinkInterceptor
    {
        private readonly TaskCompletionSource _entered =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _completed =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Entered => _entered.Task;
        public Task Completed => _completed.Task;
        public void Release() => _release.TrySetResult();

        public async ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
            TRequest request, SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next)
        {
            log.Enqueue($"{id}:before");
            _entered.TrySetResult();
            await _release.Task.ConfigureAwait(false);
            try
            {
                return await next.InvokeAsync(request).ConfigureAwait(false);
            }
            finally
            {
                log.Enqueue($"{id}:after");
                _completed.TrySetResult();
            }
        }
    }
}
