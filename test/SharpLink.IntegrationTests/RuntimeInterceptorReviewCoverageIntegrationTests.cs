using System.Collections.Concurrent;

namespace SharpLink.IntegrationTests;

public class RuntimeInterceptorReviewCoverageIntegrationTests
{
    [Test]
    public async Task StreamReturningClientCallsShouldCaptureGenerationBeforeEnumeration()
    {
        await using var harness = await InterceptorHarness.CreateAsync();
        var log = new ConcurrentQueue<string>();
        var a = new TraceClientInterceptor("A", log);
        var b = new TraceClientInterceptor("B", log);

        harness.Client.TryReplaceInterceptors([a]).RequirePublished();
        var oldServerStream = harness.Service.OptionalNullStreamAsync();
        harness.Client.TryReplaceInterceptors([b]).RequirePublished();
        await DrainOptionalNullStreamAsync(oldServerStream);
        EnsureSequence(log, "A");

        Clear(log);
        var newServerStream = harness.Service.OptionalNullStreamAsync();
        await DrainOptionalNullStreamAsync(newServerStream);
        EnsureSequence(log, "B");

        Clear(log);
        harness.Client.TryReplaceInterceptors([a]).RequirePublished();
        var oldDuplexStream = harness.Service.FailDuplexAsync(SingleValue(), CancellationToken.None);
        harness.Client.TryReplaceInterceptors([b]).RequirePublished();
        await DrainFailingDuplexAsync(oldDuplexStream);
        EnsureSequence(log, "A");

        Clear(log);
        var newDuplexStream = harness.Service.FailDuplexAsync(SingleValue(), CancellationToken.None);
        await DrainFailingDuplexAsync(newDuplexStream);
        EnsureSequence(log, "B");
    }

    [Test]
    public async Task ClientReplacementRacingStopShouldCompleteWithoutDeadlockAndRejectAfterStop()
    {
        await using var harness = await InterceptorHarness.CreateAsync();
        var replacementEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseReplacement = new ManualResetEventSlim();
        SetPrivateField(
            harness.Client,
            "_replacementStateGateEnteredForTesting",
            (Action)(() =>
            {
                replacementEntered.TrySetResult();
                releaseReplacement.Wait();
            }));

        var replacementTask = Task.Run(() =>
            harness.Client.TryReplaceInterceptors([new PassThroughClientInterceptor()]));
        await replacementEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));

        var stopStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopTask = Task.Run(async () =>
        {
            stopStarted.TrySetResult();
            await harness.Client.StopAsync();
        });
        await stopStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));

        try
        {
            Ensure(!replacementTask.IsCompleted,
                "client replacement must remain active while stop starts behind the lifecycle gate");
        }
        finally
        {
            releaseReplacement.Set();
        }

        var replacement = await replacementTask.WaitAsync(TimeSpan.FromSeconds(3));
        Ensure(replacement.Succeeded,
            "client replacement that already owns the lifecycle gate must complete before stop admission");
        await stopTask.WaitAsync(TimeSpan.FromSeconds(5));
        Ensure(harness.Client.TryReplaceInterceptors([new PassThroughClientInterceptor()]).FailureCode ==
               SharpLinkRuntimeConfigurationUpdateFailureCode.LifecycleClosed,
            "client replacement must reject after stop admission closes");
    }

    [Test]
    public async Task ServerReplacementRacingStopShouldCompleteWithoutDeadlockAndRejectAfterStop()
    {
        await using var harness = await InterceptorHarness.CreateAsync();
        var replacementEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseReplacement = new ManualResetEventSlim();
        SetPrivateField(
            harness.Server,
            "_replacementStateGateEnteredForTesting",
            (Action)(() =>
            {
                replacementEntered.TrySetResult();
                releaseReplacement.Wait();
            }));

        var replacementTask = Task.Run(() =>
            harness.Server.TryReplaceInterceptors([new PassThroughServerInterceptor()]));
        await replacementEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));

        var stopStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopTask = Task.Run(async () =>
        {
            stopStarted.TrySetResult();
            await harness.Server.StopAsync(TimeSpan.Zero);
        });
        await stopStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));

        try
        {
            Ensure(!replacementTask.IsCompleted,
                "server replacement must remain active while stop starts behind the lifecycle gate");
        }
        finally
        {
            releaseReplacement.Set();
        }

        var replacement = await replacementTask.WaitAsync(TimeSpan.FromSeconds(3));
        Ensure(replacement.Succeeded,
            "server replacement that already owns the lifecycle gate must complete before stop admission");
        await stopTask.WaitAsync(TimeSpan.FromSeconds(5));
        Ensure(harness.Server.TryReplaceInterceptors([new PassThroughServerInterceptor()]).FailureCode ==
               SharpLinkRuntimeConfigurationUpdateFailureCode.LifecycleClosed,
            "server replacement must reject after stop admission closes");
    }

    [Test]
    public async Task ConcurrentClientReplacementsShouldNeverMixPublishedGenerations()
    {
        await using var harness = await InterceptorHarness.CreateAsync();
        var traces = new ConcurrentDictionary<SharpLinkInvocationObservation, ConcurrentQueue<string>>();
        var a = new CorrelatedClientInterceptor("A", traces);
        var b = new CorrelatedClientInterceptor("B", traces);
        var c = new CorrelatedClientInterceptor("C", traces);
        var d = new CorrelatedClientInterceptor("D", traces);
        harness.Client.TryReplaceInterceptors([a, b]).RequirePublished();

        var nextRequest = 0;
        var updater = Task.Run(() =>
        {
            for (var index = 0; index < 1000; index++)
            {
                harness.Client.TryReplaceInterceptors((index & 1) == 0
                    ? [a, b]
                    : [c, d]).RequirePublished();
            }
        });

        var workers = Enumerable.Range(0, 8).Select(async _ =>
        {
            for (var index = 0; index < 50; index++)
            {
                var request = Interlocked.Increment(ref nextRequest);
                Ensure(await harness.Service.DescribeNumberAsync(request) == request + 1,
                    "client mixed-generation stress response");
            }
        }).ToArray();

        await Task.WhenAll(workers.Append(updater)).WaitAsync(TimeSpan.FromSeconds(15));
        Ensure(traces.Count == nextRequest,
            $"every client RPC must have exactly one correlated trace; expected {nextRequest}, actual {traces.Count}");
        foreach (var trace in traces)
        {
            EnsureLegalGeneration(
                trace.Value,
                System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(trace.Key).ToString());
        }
    }

    [Test]
    public async Task ConcurrentServerReplacementsShouldNeverMixPublishedGenerations()
    {
        await using var harness = await InterceptorHarness.CreateAsync();
        var traces = new ConcurrentDictionary<SharpLinkInvocationObservation, ConcurrentQueue<string>>();
        var a = new CorrelatedServerInterceptor("A", traces);
        var b = new CorrelatedServerInterceptor("B", traces);
        var c = new CorrelatedServerInterceptor("C", traces);
        var d = new CorrelatedServerInterceptor("D", traces);
        harness.Server.TryReplaceInterceptors([a, b]).RequirePublished();

        var nextRequest = 0;
        var updater = Task.Run(() =>
        {
            for (var index = 0; index < 1000; index++)
            {
                harness.Server.TryReplaceInterceptors((index & 1) == 0
                    ? [a, b]
                    : [c, d]).RequirePublished();
            }
        });

        var workers = Enumerable.Range(0, 8).Select(async _ =>
        {
            for (var index = 0; index < 50; index++)
            {
                var request = Interlocked.Increment(ref nextRequest);
                Ensure(await harness.Service.DescribeNumberAsync(request) == request + 1,
                    "server mixed-generation stress response");
            }
        }).ToArray();

        await Task.WhenAll(workers.Append(updater)).WaitAsync(TimeSpan.FromSeconds(15));
        Ensure(traces.Count == nextRequest,
            $"every server RPC must have exactly one correlated trace; expected {nextRequest}, actual {traces.Count}");
        foreach (var trace in traces)
        {
            EnsureLegalGeneration(
                trace.Value,
                System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(trace.Key).ToString());
        }
    }

    private static async Task DrainOptionalNullStreamAsync(IAsyncEnumerable<string?> stream)
    {
        var count = 0;
        await foreach (var value in stream)
        {
            Ensure(value is null, "server-streaming value");
            count++;
        }
        Ensure(count == 1, "server-streaming count");
    }

    private static async Task DrainFailingDuplexAsync(IAsyncEnumerable<int> stream)
    {
        await using var enumerator = stream.GetAsyncEnumerator();
        Ensure(await enumerator.MoveNextAsync() && enumerator.Current == 10,
            "duplex first value");
        var failure = await CaptureAsync(enumerator.MoveNextAsync().AsTask());
        Ensure(failure is SharpLinkException { Code: SharpLinkErrorCode.Internal },
            "duplex terminal failure");
    }

    private static async IAsyncEnumerable<int> SingleValue()
    {
        await Task.Yield();
        yield return 10;
    }

    private static void EnsureLegalGeneration(ConcurrentQueue<string> trace, string callId)
    {
        var actual = trace.ToArray();
        var legal = actual.SequenceEqual(["A", "B"]) || actual.SequenceEqual(["C", "D"]);
        Ensure(legal,
            $"call {callId} must match one complete published generation; actual [{string.Join(", ", actual)}]");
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

    private static void SetPrivateField<T>(object target, string fieldName, T value)
    {
        var field = target.GetType().GetField(
            fieldName,
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
            ?? throw new Exception($"cannot find private field '{fieldName}'");
        field.SetValue(target, value);
    }

    private static async Task<Exception?> CaptureAsync(Task task)
    {
        try
        {
            await task.WaitAsync(TimeSpan.FromSeconds(3));
            return null;
        }
        catch (Exception exception)
        {
            return exception;
        }
    }

    private static void Ensure(bool condition, string name)
    {
        if (!condition)
            throw new Exception($"assert failed: {name}");
    }

    private sealed class TraceClientInterceptor(string id, ConcurrentQueue<string> log)
        : ISharpLinkInterceptor
    {
        public ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
            TRequest request, SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next)
        {
            log.Enqueue(id);
            return next.InvokeAsync(request);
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

    private sealed class PassThroughClientInterceptor : ISharpLinkInterceptor
    {
        public ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
            TRequest request, SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next)
            => next.InvokeAsync(request);
    }

    private sealed class PassThroughServerInterceptor : ISharpLinkInterceptor
    {
        public ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
            TRequest request, SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next)
            => next.InvokeAsync(request);
    }
}
