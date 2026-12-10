using System.Runtime.CompilerServices;
using System.Text.Json;
using SharpLink.Abstractions;
using SharpLink.Client;
using SharpLink.Sdk;
using SharpLink.Server;

foreach (bool onServer in new[] { false, true })
{
    using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(12));
    using var cancel = new CancellationTokenSource();
    string transport = "sharp-replacement-" + Guid.NewGuid().ToString("N");
    var service = new Original();
    var replacement = new HoldOutput();
    var registration = SharpLinkInterceptorRegistration.Response<IAsyncEnumerable<int>>(replacement);
    var sb = SharpLinkServerBuilder.Create().DisableAutomaticServiceRegistration().UseSharedMemory(transport)
        .ReplaceService<IReplacementProbe>(service);
    var cb = SharpClientBuilder.Create().DisableRequestTimeout().UseSharedMemory(transport);
    if (onServer) sb.AddTypedInterceptorRegistration(registration);
    else cb.AddTypedInterceptorRegistration(registration);
    await using var server = (SharpLinkServer)sb.Build();
    await using var client = (SharpLinkClient)cb.Build();
    await server.StartAsync(guard.Token);
    await client.ConnectAsync(guard.Token);
    var proxy = client.CreateProxy<IReplacementProbe>();
    await proxy.PrepareAsync(TimeSpan.FromSeconds(5), guard.Token);
    var identity = client.GetVersionConnections().Single().ObservedSession?.PhysicalSessionId
        ?? throw new InvalidOperationException("no prepared physical Session");
    await using (var reader = proxy.Service.OutputAsync(7, CancellationToken.None).GetAsyncEnumerator(cancel.Token))
    {
        Need(await reader.MoveNextAsync().AsTask().WaitAsync(guard.Token) && reader.Current == 71, "actual replacement item");
        var pending = reader.MoveNextAsync().AsTask();
        await replacement.HangingMoveNext.Task.WaitAsync(guard.Token);
        Need(!pending.IsCompleted && !replacement.Exited.Task.IsCompleted, "the replacement truly suspended");
        cancel.Cancel();
        try
        {
            await pending.WaitAsync(guard.Token);
            throw new InvalidOperationException("cancellation should interrupt the pending public read");
        }
        catch (OperationCanceledException) when (!guard.IsCancellationRequested) { }
        await replacement.Exited.Task.WaitAsync(guard.Token);
    }

    var drain = (ISharpLinkClientDrainInspector)client;
    while (drain.ActiveCallCount != 0 || server.ActiveCallCountForDiagnostics != 0 ||
           server.PendingCallAdmissionsForDiagnostics != 0)
        await Task.Delay(5, guard.Token);
    Need(replacement.Starts == 1 && replacement.Disposals == 1 && service.Starts == 0,
        "the replacement drained exactly once and did not enumerate the original result");
    Need(await proxy.Service.EchoAsync(7, guard.Token) == 7 &&
         client.GetVersionConnections().Single().ObservedSession?.PhysicalSessionId == identity,
        "the same prepared Session is still usable after physical drain");
    Console.WriteLine(JsonSerializer.Serialize(new
    {
        Role = onServer ? "server" : "client",
        Transport = "Windows SHM", Session = identity, PendingRead = true, Canceled = true,
        replacement.Starts, replacement.Disposals, OriginalStarts = service.Starts,
        ClientActive = drain.ActiveCallCount, ServerActive = server.ActiveCallCountForDiagnostics,
        Measured = false
    }));
}

static void Need(bool value, string description)
{
    if (!value) throw new InvalidOperationException(description);
}

[RpcContract]
public interface IReplacementProbe : IService
{
    IAsyncEnumerable<int> OutputAsync(int seed, CancellationToken cancellationToken);
    ValueTask<int> EchoAsync(int value, CancellationToken cancellationToken);
}

[RpcService]
public sealed class Original : IReplacementProbe
{
    internal int Starts;
    public ValueTask<int> EchoAsync(int value, CancellationToken cancellationToken) => ValueTask.FromResult(value);
    public async IAsyncEnumerable<int> OutputAsync(int seed, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref Starts);
        await Task.CompletedTask.ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        yield return seed;
    }
}

internal sealed class HoldOutput : ISharpLinkResponseInterceptor<IAsyncEnumerable<int>>
{
    internal readonly TaskCompletionSource HangingMoveNext = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal readonly TaskCompletionSource Exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal int Starts;
    internal int Disposals;
    public IAsyncEnumerable<int> OnResponse(IAsyncEnumerable<int> response, SharpLinkUnaryCallContext context)
        => Produce();

    private async IAsyncEnumerable<int> Produce([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref Starts);
        try
        {
            yield return 71;
            var wait = Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            if (wait.IsCompleted || !cancellationToken.CanBeCanceled)
                throw new InvalidOperationException("the actual replacement enumeration token cannot be witnessed");
            await new ObserveRegistration(wait, HangingMoveNext);
        }
        finally
        {
            Interlocked.Increment(ref Disposals);
            Exited.TrySetResult();
        }
    }

    private readonly struct ObserveRegistration(Task task, TaskCompletionSource registered)
    {
        public Awaiter GetAwaiter() => new(task.ConfigureAwait(false).GetAwaiter(), registered);

        internal readonly struct Awaiter(ConfiguredTaskAwaitable.ConfiguredTaskAwaiter awaiter,
            TaskCompletionSource registered) : ICriticalNotifyCompletion
        {
            public bool IsCompleted => awaiter.IsCompleted;
            public void GetResult() => awaiter.GetResult();
            public void OnCompleted(Action continuation)
            {
                awaiter.OnCompleted(continuation);
                registered.TrySetResult();
            }
            public void UnsafeOnCompleted(Action continuation)
            {
                awaiter.UnsafeOnCompleted(continuation);
                registered.TrySetResult();
            }
        }
    }

}
