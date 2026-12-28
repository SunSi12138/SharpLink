using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

namespace SharpLink.IntegrationTests;

public class RuntimeInterceptorUnwindIntegrationTests
{
    [Test]
    public async Task ClientFaultUnwindShouldRetainCapturedGenerationAcrossReplacement()
    {
        await using var harness = await InterceptorHarness.CreateAsync();
        var oldLog = new ConcurrentQueue<string>();
        var newLog = new ConcurrentQueue<string>();
        var a = new UnwindClientInterceptor("A", oldLog);
        var b = new UnwindClientInterceptor("B", oldLog);
        var c = new GatedUnwindClientInterceptor("C", oldLog);
        harness.Client.TryReplaceInterceptors([a, b, c]).RequirePublished();

        var call = harness.Service.FailAsync().AsTask();
        await c.UnwindObserved.WaitAsync(TimeSpan.FromSeconds(3));
        Ensure(!call.IsCompleted,
            "client fault must remain gated inside the captured interceptor unwind");
        EnsureSequence(oldLog, "A:before", "B:before", "C:before", "C:catch");

        harness.Client.TryReplaceInterceptors([
            new UnwindClientInterceptor("X", newLog),
            new UnwindClientInterceptor("Y", newLog),
            new UnwindClientInterceptor("Z", newLog)]).RequirePublished();
        c.Release();

        var failure = await CaptureExceptionAsync(call).WaitAsync(TimeSpan.FromSeconds(5));
        Ensure(failure is SharpLinkException { Code: SharpLinkErrorCode.Internal },
            "client fault must retain the mapped terminal failure");
        await Task.WhenAll(a.Completed, b.Completed, c.Completed).WaitAsync(TimeSpan.FromSeconds(3));
        EnsureOldGenerationUnwind(oldLog);
        Ensure(newLog.IsEmpty,
            "replacement generation must not enter while the old client fault unwinds");
    }

    [Test]
    public async Task ClientCancellationUnwindShouldRetainCapturedGenerationAcrossReplacement()
    {
        await using var harness = await InterceptorHarness.CreateAsync();
        var oldLog = new ConcurrentQueue<string>();
        var newLog = new ConcurrentQueue<string>();
        var a = new UnwindClientInterceptor("A", oldLog);
        var b = new UnwindClientInterceptor("B", oldLog);
        var c = new GatedUnwindClientInterceptor("C", oldLog);
        harness.Client.TryReplaceInterceptors([a, b, c]).RequirePublished();

        using var cancellation = new CancellationTokenSource();
        var requestEnumerationStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var call = harness.Service.SumStreamAsync(
            CancellationDrivenInput(requestEnumerationStarted, cancellation.Token),
            cancellation.Token).AsTask();
        try
        {
            await requestEnumerationStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await cancellation.CancelAsync();
            await c.UnwindObserved.WaitAsync(TimeSpan.FromSeconds(3));
            var failure = await CaptureExceptionAsync(call).WaitAsync(TimeSpan.FromSeconds(5));
            Ensure(failure is OperationCanceledException
                   || failure is SharpLinkException { Code: SharpLinkErrorCode.Cancelled },
                "caller cancellation must surface while the original interceptor chain is still unwinding");
            Ensure(!a.Completed.IsCompleted && !b.Completed.IsCompleted && !c.Completed.IsCompleted,
                "physical completion must remain gated inside the captured interceptor unwind");
            EnsureSequence(oldLog, "A:before", "B:before", "C:before", "C:catch");

            harness.Client.TryReplaceInterceptors([
                new UnwindClientInterceptor("X", newLog),
                new UnwindClientInterceptor("Y", newLog),
                new UnwindClientInterceptor("Z", newLog)]).RequirePublished();
        }
        finally
        {
            c.Release();
        }

        await Task.WhenAll(a.Completed, b.Completed, c.Completed).WaitAsync(TimeSpan.FromSeconds(3));
        EnsureOldGenerationUnwind(oldLog);
        Ensure(newLog.IsEmpty,
            "replacement generation must not enter while the old client cancellation unwinds");
    }

    [Test]
    public async Task ServerFaultUnwindShouldRetainCapturedGenerationAcrossReplacement()
    {
        await using var harness = await InterceptorHarness.CreateAsync();
        var oldLog = new ConcurrentQueue<string>();
        var newLog = new ConcurrentQueue<string>();
        var a = new UnwindServerInterceptor("A", oldLog);
        var b = new UnwindServerInterceptor("B", oldLog);
        var c = new GatedUnwindServerInterceptor("C", oldLog);
        harness.Server.TryReplaceInterceptors([a, b, c]).RequirePublished();

        var call = harness.Service.FailAsync().AsTask();
        await c.UnwindObserved.WaitAsync(TimeSpan.FromSeconds(3));
        Ensure(!call.IsCompleted,
            "server fault must remain gated inside the captured interceptor unwind");
        EnsureSequence(oldLog, "A:before", "B:before", "C:before", "C:catch");

        harness.Server.TryReplaceInterceptors([
            new UnwindServerInterceptor("X", newLog),
            new UnwindServerInterceptor("Y", newLog),
            new UnwindServerInterceptor("Z", newLog)]).RequirePublished();
        c.Release();

        var failure = await CaptureExceptionAsync(call).WaitAsync(TimeSpan.FromSeconds(5));
        Ensure(failure is SharpLinkException { Code: SharpLinkErrorCode.Internal },
            "server fault must retain the mapped terminal failure");
        await Task.WhenAll(a.Completed, b.Completed, c.Completed).WaitAsync(TimeSpan.FromSeconds(3));
        EnsureOldGenerationUnwind(oldLog);
        Ensure(newLog.IsEmpty,
            "replacement generation must not enter while the old server fault unwinds");
    }

    private static async IAsyncEnumerable<int> CancellationDrivenInput(
        TaskCompletionSource enumerationStarted,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        enumerationStarted.TrySetResult();
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
        yield break;
    }

    private static async Task<Exception?> CaptureExceptionAsync(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
            return null;
        }
        catch (Exception exception)
        {
            return exception;
        }
    }

    private static void EnsureOldGenerationUnwind(ConcurrentQueue<string> log)
        => EnsureSequence(
            log,
            "A:before", "B:before", "C:before", "C:catch", "C:after",
            "B:catch", "B:after", "A:catch", "A:after");

    private static void EnsureSequence(ConcurrentQueue<string> log, params string[] expected)
    {
        var actual = log.ToArray();
        Ensure(actual.SequenceEqual(expected),
            $"pipeline order expected [{string.Join(", ", expected)}], actual [{string.Join(", ", actual)}]");
    }

    private static void Ensure(bool condition, string name)
    {
        if (!condition)
            throw new Exception($"assert failed: {name}");
    }

    private sealed class UnwindClientInterceptor(string id, ConcurrentQueue<string> log)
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
            catch
            {
                log.Enqueue($"{id}:catch");
                throw;
            }
            finally
            {
                log.Enqueue($"{id}:after");
                _completed.TrySetResult();
            }
        }
    }

    private sealed class GatedUnwindClientInterceptor(string id, ConcurrentQueue<string> log)
        : ISharpLinkInterceptor
    {
        private readonly TaskCompletionSource _unwindObserved =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _completed =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task UnwindObserved => _unwindObserved.Task;
        public Task Completed => _completed.Task;
        public void Release() => _release.TrySetResult();

        public async ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
            TRequest request, SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next)
        {
            log.Enqueue($"{id}:before");
            try
            {
                return await next.InvokeAsync(request).ConfigureAwait(false);
            }
            catch
            {
                log.Enqueue($"{id}:catch");
                _unwindObserved.TrySetResult();
                await _release.Task.ConfigureAwait(false);
                throw;
            }
            finally
            {
                log.Enqueue($"{id}:after");
                _completed.TrySetResult();
            }
        }
    }

    private sealed class UnwindServerInterceptor(string id, ConcurrentQueue<string> log)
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
            catch
            {
                log.Enqueue($"{id}:catch");
                throw;
            }
            finally
            {
                log.Enqueue($"{id}:after");
                _completed.TrySetResult();
            }
        }
    }

    private sealed class GatedUnwindServerInterceptor(string id, ConcurrentQueue<string> log)
        : ISharpLinkInterceptor
    {
        private readonly TaskCompletionSource _unwindObserved =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _completed =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task UnwindObserved => _unwindObserved.Task;
        public Task Completed => _completed.Task;
        public void Release() => _release.TrySetResult();

        public async ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
            TRequest request, SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next)
        {
            log.Enqueue($"{id}:before");
            try
            {
                return await next.InvokeAsync(request).ConfigureAwait(false);
            }
            catch
            {
                log.Enqueue($"{id}:catch");
                _unwindObserved.TrySetResult();
                await _release.Task.ConfigureAwait(false);
                throw;
            }
            finally
            {
                log.Enqueue($"{id}:after");
                _completed.TrySetResult();
            }
        }
    }
}
